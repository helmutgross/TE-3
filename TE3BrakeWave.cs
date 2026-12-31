using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using DV.Simulation.Brake;
using HarmonyLib;
using UnityEngine;

namespace TE3Logic
{
	public static class TE3BrakeWave
	{
		internal const float Atmosphere = 1f;
		internal const float NominalGaugePressure = 5.2f;
		internal const float MaxGaugePressure = 6f;
		internal const float StabilizerRate = 0.002f;
		private const float NominalPressure = NominalGaugePressure + Atmosphere;
		// Коэффициент выравнивания между соседними участками магистрали.
		private const float ExchangePerSecond = 12f;
		private const int ExchangeSubsteps = 4;
		private const float ReleasePressureTolerance = 0.015f;
		private const float MaxReleasePressureTolerance = 0.12f;
		private const float MaxReleasePressureDropPerSecond = 0.01f;
		private const float ReleaseSettleTime = 0.75f;
		// Малая фоновая утечка одного участка при номинальной ТМ.
		private const float NominalPipeLeakRate = 0.003f;
		private const float EqualizingCheckValveRate = 8f;
		private const float SettledDifference = 0.01f;
		private const int MaxRegulatorLength = 8;
		private const float WaveProbeThreshold = 0.05f;
		private const float WaveProbeTimeout = 30f;

		private sealed class Pipe
		{
			public float Pressure;
			public float Exchange;
			public float? NetworkPressure;
			public float PreviousValvePressure;
			public float OverchargeReference = NominalPressure;
			public float NominalReleaseTime;
			public float NominalReleaseTolerance;
		}

		private sealed class BrakesetState
		{
			public uint ValveRevision;
			public bool HasTE3;
			public bool Active;
			public TE3_395_Behavior Controller;
			public BrakeSystem ControllerBrake;
			public bool Stabilizing;
			public bool ChargingAtNominal;
			public float ControllerExchangeLoss;
			public int LastProbePosition = -1;
			public WaveProbe Probe;
			public readonly List<Pipe> Segments = new List<Pipe>();
			public readonly List<int> ConnectedEdges = new List<int>();
		}

		private sealed class WaveProbe
		{
			public float StartedAt;
			public BrakeSystem Head;
			public BrakeSystem Rear;
			public float HeadPipe;
			public float RearPipe;
			public float RearCylinder;
			public float? HeadPipeDelay;
			public float? RearPipeDelay;
			public float? RearCylinderDelay;
			public string HeadId;
			public string RearId;
		}

		private static ConditionalWeakTable<BrakeSystem, Pipe> pipes =
			new ConditionalWeakTable<BrakeSystem, Pipe>();
		private static ConditionalWeakTable<Brakeset, BrakesetState> brakesets =
			new ConditionalWeakTable<Brakeset, BrakesetState>();
		private static readonly ConditionalWeakTable<Brakeset, BrakesetState>.CreateValueCallback createBrakesetState =
			set => new BrakesetState { ValveRevision = unchecked(TE3PatchCache.ValveRevision - 1) };
		private static Brakeset activeSet;

		private static Pipe GetPipe(BrakeSystem bs)
		{
			return pipes.GetValue(bs, key => new Pipe
			{
				Pressure = key.brakePipePressure,
				PreviousValvePressure = key.brakePipePressure
			});
		}

		public static void Shutdown()
		{
			pipes = new ConditionalWeakTable<BrakeSystem, Pipe>();
			brakesets = new ConditionalWeakTable<Brakeset, BrakesetState>();
			activeSet = null;
		}

		public static void ResetNetworkPressure()
		{
			Shutdown();
		}

		public static void SetNetworkPressure(BrakeSystem bs, float pressure)
		{
			if (Te3Net.IsClient && bs != null)
				GetPipe(bs).NetworkPressure = Mathf.Max(Atmosphere, pressure);
		}

		public static float GetUnsmoothed(BrakeSystem bs)
		{
			if (bs == null)
				return Atmosphere;
			if (pipes.TryGetValue(bs, out var pipe))
				return Te3Net.IsClient ? pipe.NetworkPressure ?? bs.brakePipePressure : pipe.Pressure;
			return Te3Net.IsClient ? bs.brakePipePressure : bs.brakeset?.pipePressure ?? bs.brakePipePressure;
		}

		// Только рабочий кран вызывает этот метод. Возвращаем подъём местного
		// давления, чтобы вычесть поданный воздух из ГР той же секции.
		internal static float Regulate(BrakeSystem bs, float target, float fillRate, float ventRate, float dt,
			bool stabilizing = false)
		{
			if (!Te3Net.IsAuthority || bs == null)
				return 0f;
			Pipe pipe = GetPipe(bs);
			target = Mathf.Clamp(target, Atmosphere, MaxGaugePressure + Atmosphere);
			int length = Math.Min(MaxRegulatorLength, bs.brakeset?.cars.Count ?? 1);
			float oldPressure = pipe.Pressure;
			float step = (target > oldPressure ? fillRate : ventRate) * length * dt;
			if (bs.brakeset != null && brakesets.TryGetValue(bs.brakeset, out var state) && state.ControllerBrake == bs)
			{
				// В II восполняем расход на наполнение соседних участков, пока
				// УР остаётся сверхзаряженным. Предел подачи задаёт цель крана.
				if (stabilizing && state.Stabilizing && target > oldPressure)
					step += state.ControllerExchangeLoss;
				state.ControllerExchangeLoss = 0f;
			}
			if (stabilizing && oldPressure > NominalPressure && target < oldPressure)
			{
				target = Mathf.Max(target, NominalPressure);
				step = StabilizerRate * dt;
			}
			pipe.Pressure = Mathf.MoveTowards(oldPressure, target, step);
			return Mathf.Max(0f, pipe.Pressure - oldPressure);
		}

		internal static void SetController(BrakeSystem bs, TE3_395_Behavior valve)
		{
			if (bs.brakeset == null)
				return;
			var state = brakesets.GetValue(bs.brakeset, createBrakesetState);
			if (state.ControllerBrake != bs)
			{
				state.ControllerBrake = bs;
				state.ControllerExchangeLoss = 0f;
				state.Probe = null;
				state.LastProbePosition = -1;
			}
			state.Controller = valve;
		}

		internal static float LocomotiveBrakeReference(BrakeSystem bs, float pressure)
		{
			return Mathf.Max(GetPipe(bs).OverchargeReference, pressure) - Atmosphere;
		}

		internal static void TraceBrakeStep(BrakeSystem head, int position, bool emergency)
		{
			Brakeset set = head.brakeset;
			if (set == null || !brakesets.TryGetValue(set, out var state))
				return;

			bool positionChanged = state.LastProbePosition != position;
			state.LastProbePosition = position;
			if (emergency || position <= 1 || position == 6)
			{
				FinishWaveProbe(state, "прерван");
				return;
			}
			if (!positionChanged || (position != 4 && position != 5))
				return;

			int headIndex = set.cars.IndexOf(head);
			BrakeSystem rear = null;
			int rearDistance = 0;
			for (int i = 0; i < set.cars.Count; i++)
			{
				BrakeSystem candidate = set.cars[i];
				int distance = Math.Abs(i - headIndex);
				if (distance <= rearDistance || TE3PatchCache.BrakeValve(candidate)?.CombineCockDoubleTraction != true)
					continue;
				rear = candidate;
				rearDistance = distance;
			}
			if (rear == null)
				return;

			FinishWaveProbe(state, "новая ступень");
			var probe = new WaveProbe
			{
				StartedAt = Time.fixedTime,
				Head = head,
				Rear = rear,
				HeadPipe = GetUnsmoothed(head),
				RearPipe = GetUnsmoothed(rear),
				RearCylinder = rear.brakeCylinderPressureUnsmoothed,
				HeadId = head.GetComponentInParent<TrainCar>()?.ID ?? "-",
				RearId = rear.GetComponentInParent<TrainCar>()?.ID ?? "-"
			};
			state.Probe = probe;
			TE3Log.WriteFile("BRAKE-WAVE", $"старт {probe.HeadId} -> {probe.RearId} | 395={(position == 4 ? "V" : "VA")}"
				+ $" единиц={set.cars.Count} участков_между={rearDistance} порог={WaveProbeThreshold:F2} бар"
				+ $" ТМ_голова={probe.HeadPipe - Atmosphere:F3} ТМ_зад={probe.RearPipe - Atmosphere:F3}"
				+ $" ТЦ_зад={probe.RearCylinder - Atmosphere:F3}");
		}

		private static void SampleWaveProbe(Brakeset set, BrakesetState state)
		{
			var probe = state.Probe;
			if (probe == null)
				return;
			if (probe.Head.brakeset != set || probe.Rear.brakeset != set)
			{
				FinishWaveProbe(state, "состав изменился");
				return;
			}
			float elapsed = Time.fixedTime - probe.StartedAt;
			if (!probe.HeadPipeDelay.HasValue && probe.HeadPipe - GetUnsmoothed(probe.Head) >= WaveProbeThreshold)
				probe.HeadPipeDelay = elapsed;
			if (!probe.RearPipeDelay.HasValue && probe.RearPipe - GetUnsmoothed(probe.Rear) >= WaveProbeThreshold)
				probe.RearPipeDelay = elapsed;
			if (!probe.RearCylinderDelay.HasValue && probe.Rear.brakeCylinderPressureUnsmoothed - probe.RearCylinder >= WaveProbeThreshold)
				probe.RearCylinderDelay = elapsed;
			if (probe.HeadPipeDelay.HasValue && probe.RearPipeDelay.HasValue && probe.RearCylinderDelay.HasValue)
				FinishWaveProbe(state, "пороги достигнуты");
			else if (elapsed >= WaveProbeTimeout)
				FinishWaveProbe(state, "таймаут");
		}

		private static void FinishWaveProbe(BrakesetState state, string reason)
		{
			var probe = state.Probe;
			if (probe == null)
				return;
			state.Probe = null;
			TE3Log.WriteFile("BRAKE-WAVE", $"{probe.HeadId} -> {probe.RearId} | {reason} | секунды от ступени:"
				+ $" ТМ_голова={probe.HeadPipeDelay?.ToString("F2") ?? "-"} ТМ_зад={probe.RearPipeDelay?.ToString("F2") ?? "-"}"
				+ $" ТЦ_зад={probe.RearCylinderDelay?.ToString("F2") ?? "-"}");
		}

		internal static void LogPressureProfile(BrakeSystem master, string tag, string summary)
		{
			Brakeset set = master.brakeset;
			if (set == null)
			{
				TE3Log.WriteFile(tag, summary + " | состав=нет");
				return;
			}

			bool waveStabilizing = brakesets.TryGetValue(set, out var state) && state.Stabilizing;
			var line = new StringBuilder(summary);
			line.Append(" | единиц=").Append(set.cars.Count)
				.Append(" стабилизация_волны=").Append(waveStabilizing)
				.Append(" | №:ID ТМ/ТЦ/опора ВР");
			for (int i = 0; i < set.cars.Count; i++)
			{
				BrakeSystem section = set.cars[i];
				TrainCar car = section.GetComponentInParent<TrainCar>();
				float pipe = GetUnsmoothed(section);
				float reference = section.controlReservoirPressure;
				if (TE3PatchCache.HasTE3_395Behavior(section) && pipes.TryGetValue(section, out var local))
					reference = Mathf.Max(local.OverchargeReference, pipe);

				line.Append(" | ").Append(i + 1).Append(':').Append(car ? car.ID : "-");
				if (section == master)
					line.Append('*');
				line.AppendFormat(" {0:F3}/{1:F3}/{2:F3}", pipe - Atmosphere,
					section.brakeCylinderPressureUnsmoothed - Atmosphere, reference - Atmosphere);
				if (section.Front.IsOpenToAtmosphere || section.Rear.IsOpenToAtmosphere)
					line.Append(" открыт_конец");
			}
			TE3Log.WriteFile(tag, line.ToString());
		}

		private static float TrackStabilization(float reference, float previousPressure, float pressure, float dt)
		{
			float drop = previousPressure - pressure;
			if (reference <= NominalPressure || drop > StabilizerRate * MaxRegulatorLength * dt + 0.00001f)
				return reference;
			// При повторной зарядке после торможения номинал снова
			// становится опорой, когда волна отпуска дошла до вагона.
			if (previousPressure < NominalPressure && pressure >= NominalPressure)
				return Mathf.Min(reference, pressure);
			if (previousPressure < NominalPressure)
				return reference;
			float target = Mathf.Max(NominalPressure, pressure);
			float overchargeDrop = Mathf.Max(0f, previousPressure - target);
			float correction = Mathf.Max(overchargeDrop, StabilizerRate * dt);
			return reference > target ? Mathf.MoveTowards(reference, target, correction) : reference;
		}

		internal static float PipeVolume(Brakeset set)
		{
			return set != null ? set.pipeVolume / set.cars.Count : 10f;
		}

		internal static float SupplyPipeFromEqualizingReservoir(BrakeSystem bs, float reservoirGaugePressure, float dt)
		{
			Pipe pipe = GetPipe(bs);
			pipe.Pressure = TransferFromEqualizingReservoir(pipe.Pressure, ref reservoirGaugePressure,
				PipeVolume(bs.brakeset), dt);
			return reservoirGaugePressure;
		}

		private static float TransferFromEqualizingReservoir(float pipePressure, ref float reservoirGaugePressure,
			float pipeVolume, float dt)
		{
			float difference = reservoirGaugePressure + Atmosphere - pipePressure;
			if (difference <= 0f || pipeVolume <= 0f || dt <= 0f)
				return pipePressure;

			// Обратный клапан пропускает только из УР в ТМ. Переток
			// затухает при выравнивании и сохраняет количество воздуха.
			const float reservoirVolume = BrakeSystemConsts.EQUALIZING_RESERVOIR_VOLUME;
			float transfer = difference * (1f - Mathf.Exp(-EqualizingCheckValveRate * dt))
				* (reservoirVolume * pipeVolume / (reservoirVolume + pipeVolume));
			reservoirGaugePressure -= transfer / reservoirVolume;
			return pipePressure + transfer / pipeVolume;
		}

		private static float ApplyNaturalPipeLeak(float pressure, float dt)
		{
			float gaugePressure = Mathf.Max(0f, pressure - Atmosphere);
			float leak = NominalPipeLeakRate * gaugePressure / NominalGaugePressure;
			return Atmosphere + Mathf.Max(0f, gaugePressure - leak * dt);
		}

		private static bool Prepare(Brakeset set, float dt)
		{
			// Игра создаёт новый Brakeset при соединении и разделении рукавов.
			// Обычные составы проверяем только при создании такого набора
			// или при изменении списка активных кранов ТЭ-3.
			BrakesetState state = brakesets.GetValue(set, createBrakesetState);
			uint revision = TE3PatchCache.ValveRevision;
			if (state.ValveRevision != revision)
			{
				state.ValveRevision = revision;
				state.HasTE3 = false;
				state.Active = false;
				foreach (BrakeSystem car in set.cars)
				{
					if (TE3PatchCache.HasTE3_395Behavior(car))
					{
						state.HasTE3 = true;
						state.Active = true;
						break;
					}
					state.Active |= pipes.TryGetValue(car, out _);
				}
			}
			if (!state.Active)
				return false;

			// После разъединения сохраняем местное давление в бывших
			// вагонах ТЭ-3 до выравнивания в их новом brakeset.
			float min = float.PositiveInfinity;
			float max = float.NegativeInfinity;
			bool closed = true;
			state.Stabilizing = state.Controller != null && state.Controller.CanStabilizeBrakePipe(set);
			state.ChargingAtNominal = state.Controller != null && state.Controller.CanRestoreNominalBrakeReference(set);
			state.Segments.Clear();
			int controllerIndex = -1;
			for (int i = 0; i < set.cars.Count; i++)
			{
				BrakeSystem car = set.cars[i];
				Pipe pipe = GetPipe(car);
				state.Segments.Add(pipe);
				if (car == state.ControllerBrake)
					controllerIndex = i;
				min = Mathf.Min(min, pipe.Pressure);
				max = Mathf.Max(max, pipe.Pressure);
				if (car.Front.IsOpenToAtmosphere || car.Rear.IsOpenToAtmosphere
					|| TE3PatchCache.BrakeValve(car)?.EmergencyBrakeVentActive == true)
					closed = false;
			}
			state.Stabilizing &= closed;
			state.ChargingAtNominal &= closed;
			if (!state.HasTE3 && max - min < SettledDifference)
			{
				PublishAverage(set);
				foreach (BrakeSystem car in set.cars)
					pipes.Remove(car);
				state.Active = false;
				return false;
			}

			state.ConnectedEdges.Clear();
			for (int i = 1; i < set.cars.Count; i++)
			{
				BrakeSystem left = set.cars[i - 1];
				BrakeSystem right = set.cars[i];
				if (ConnectedTo(left.Front, right) || ConnectedTo(left.Rear, right))
					state.ConnectedEdges.Add(i);
			}
			bool connected = controllerIndex >= 0 && state.ConnectedEdges.Count == set.cars.Count - 1;
			state.Stabilizing &= connected;
			state.ChargingAtNominal &= connected;
			if (state.ChargingAtNominal)
			{
				for (int i = 0; i < set.cars.Count; i++)
				{
					int distance = Math.Abs(i - controllerIndex);
					int branchLength = i < controllerIndex ? controllerIndex : set.cars.Count - 1 - controllerIndex;
					// Утечки участков складываются в сторону крана. Для каждого
					// участка учитываем длину его ветви и расстояние до крана.
					float accumulatedLeak = NominalPipeLeakRate * distance * (2f * branchLength - distance + 1f);
					state.Segments[i].NominalReleaseTolerance = Mathf.Min(MaxReleasePressureTolerance,
						ReleasePressureTolerance + accumulatedLeak / (ExchangePerSecond * ExchangeSubsteps));
				}
			}
			Pipe controllerPipe = connected ? state.Segments[controllerIndex] : null;
			float beforeExchange = controllerPipe?.Pressure ?? 0f;
			ExchangeBrakePipe(state, Mathf.Min(0.24f, dt * ExchangePerSecond));
			state.ControllerExchangeLoss = controllerPipe != null
				? Mathf.Max(0f, beforeExchange - controllerPipe.Pressure) : 0f;
			return true;
		}

		// Подшаг сохраняет количество воздуха при штатном одинаковом
		// объёме участков. Темпы самого крана и ВР считаются отдельно.
		private static void ExchangeBrakePipe(BrakesetState state, float fraction)
		{
			for (int step = 0; step < ExchangeSubsteps; step++)
			{
				foreach (int edge in state.ConnectedEdges)
				{
					Pipe a = state.Segments[edge - 1];
					Pipe b = state.Segments[edge];
					float transfer = (a.Pressure - b.Pressure) * fraction;
					a.Exchange -= transfer;
					b.Exchange += transfer;
				}
				foreach (Pipe pipe in state.Segments)
				{
					pipe.Pressure += pipe.Exchange;
					pipe.Exchange = 0f;
				}
			}
		}

		private static bool ReadyToRestoreNominal(Pipe pipe, float pressure, bool chargingAtNominal,
			float tolerance, float dt)
		{
			if (!chargingAtNominal || pressure < NominalPressure - tolerance
				|| pressure > NominalPressure + ReleasePressureTolerance
				|| pipe.PreviousValvePressure - pressure > MaxReleasePressureDropPerSecond * dt)
			{
				pipe.NominalReleaseTime = 0f;
				return false;
			}
			pipe.NominalReleaseTime = Mathf.Min(ReleaseSettleTime, pipe.NominalReleaseTime + dt);
			return pipe.NominalReleaseTime >= ReleaseSettleTime;
		}

		private static bool ConnectedTo(HoseAndCock hose, BrakeSystem other)
		{
			return hose.IsFullyConnected && hose.connectedTo.parentSystem == other;
		}

		private static void PublishAverage(Brakeset set)
		{
			float total = 0f;
			foreach (BrakeSystem car in set.cars)
				total += GetPipe(car).Pressure;
			set.pipePressure = total / set.cars.Count;
		}

		[HarmonyPatch(typeof(Brakeset), "Tick")]
		private static class BrakesetTickPatch
		{
			private static void Prefix(Brakeset __instance, float dt, out bool __state)
			{
				__state = Te3Net.IsAuthority && Prepare(__instance, dt);
				if (__state)
					activeSet = __instance;
			}

			private static Exception Finalizer(Brakeset __instance, bool __state, Exception __exception)
			{
				if (__state)
				{
					activeSet = null;
					PublishAverage(__instance);
					if (brakesets.TryGetValue(__instance, out var state))
						SampleWaveProbe(__instance, state);
				}
				return __exception;
			}
		}

		[HarmonyPatch(typeof(BrakeSystem), nameof(BrakeSystem.Tick))]
		private static class CarTickPatch
		{
			private struct OriginalPipe
			{
				public Brakeset Set;
				public float Pressure;
				public float Volume;
			}

			private static void Prefix(BrakeSystem __instance, float dt, out OriginalPipe __state)
			{
				__state = default;
				if (activeSet == null || __instance.brakeset != activeSet)
					return;
				__state = new OriginalPipe
				{
					Set = activeSet,
					Pressure = activeSet.pipePressure,
					Volume = activeSet.pipeVolume
				};
				Pipe pipe = GetPipe(__instance);
				activeSet.pipeVolume = PipeVolume(activeSet);
				activeSet.pipePressure = pipe.Pressure;
				if (__instance.gameParams.PressureLeakAllowed)
					activeSet.pipePressure = ApplyNaturalPipeLeak(activeSet.pipePressure, dt);
				// Штатный Brakeset ведёт звук концевого крана и флаг утечки.
				// Его общий сброс заменяем местным сбросом на открытом конце.
				if (__instance.Front.IsOpenToAtmosphere)
					VentEnd(activeSet, dt);
				if (__instance.Rear.IsOpenToAtmosphere)
					VentEnd(activeSet, dt);

				float pressure = activeSet.pipePressure;
				if (brakesets.TryGetValue(activeSet, out var state))
				{
					if (state.Stabilizing)
					{
						pipe.OverchargeReference = TrackStabilization(pipe.OverchargeReference,
							pipe.PreviousValvePressure, pressure, dt);
						__instance.controlReservoirPressure = TrackStabilization(__instance.controlReservoirPressure,
							pipe.PreviousValvePressure, pressure, dt);
					}
					bool te3 = TE3PatchCache.HasTE3_395Behavior(__instance);
					float reference = te3 ? pipe.OverchargeReference : __instance.controlReservoirPressure;
					if (reference > NominalPressure + 0.0001f && ReadyToRestoreNominal(pipe, pressure,
						state.ChargingAtNominal, pipe.NominalReleaseTolerance, dt))
					{
						var car = __instance.GetComponentInParent<TrainCar>();
						TE3Log.WriteFile("BRAKE-REFERENCE", $"[{car?.ID}] отпуск: ТМ={pressure - Atmosphere:F3}"
							+ $" опора={reference - Atmosphere:F3}->{NominalGaugePressure:F3}");
						pipe.OverchargeReference = Mathf.Min(pipe.OverchargeReference, NominalPressure);
						__instance.controlReservoirPressure = Mathf.Min(__instance.controlReservoirPressure, NominalPressure);
						pipe.NominalReleaseTime = 0f;
					}
					else if (reference <= NominalPressure + 0.0001f)
						pipe.NominalReleaseTime = 0f;
				}
				pipe.OverchargeReference = Mathf.Max(pipe.OverchargeReference, pressure);
				pipe.PreviousValvePressure = pressure;
			}

			private static void VentEnd(Brakeset set, float dt)
			{
				BrakeSystem.VentToAtmosphere(dt, ref set.pipePressure, set.pipeVolume,
					BrakeSystemConsts.ANGLE_COCK_EQ_SPEED_MULTIPLIER);
			}

			private static Exception Finalizer(BrakeSystem __instance, OriginalPipe __state, Exception __exception)
			{
				if (__state.Set != null)
				{
					GetPipe(__instance).Pressure = Mathf.Max(Atmosphere, __state.Set.pipePressure);
					__state.Set.pipePressure = __state.Pressure;
					__state.Set.pipeVolume = __state.Volume;
				}
				return __exception;
			}
		}

		[HarmonyPatch(typeof(BrakeSystem), nameof(BrakeSystem.SetBrakePipePressure))]
		private static class SetPressurePatch
		{
			private static void Postfix(BrakeSystem __instance)
			{
				if (Te3Net.IsAuthority && __instance.brakeset?.cars.Count == 1
					&& pipes.TryGetValue(__instance, out var pipe))
					pipe.Pressure = __instance.brakeset.pipePressure;
			}
		}
	}
}
