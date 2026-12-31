using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DV.Simulation.Brake;
using HarmonyLib;
using LocoSim.Implementations;
using UnityEngine;

namespace TE3Logic
{
	public static class Te3MpDiagnostics
	{
		private static readonly HashSet<string> Inputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"brake.EXT_IN", "TrainBrake.EXT_IN", "Combine367.EXT_IN", "Combine367",
			"reverser.CONTROL_EXT_IN", "reverser.EXT_IN", "ext_reverser.EXT_IN",
			"brakeCutout.EXT_IN", "indBrake.EXT_IN", "Manometry_ON.EXT_IN",
			"RB1.EXT_IN", "KranEPK.EXT_IN", "KluchEPK.EXT_IN", "Kluch_EPK.EXT_IN",
			"EPK_FUSE.EXT_IN", "EPK_control.EXT_IN", "zvukepk.EXT_IN",
			"Start_2section.EXT_IN", "Start_2section", "de.IGNITION_EXT_IN",
			"de.IGNITION_IN_PROGRESS", "de.ENGINE_ON", "Dvizenie.EXT_IN", FieldSteps.TransitionSwitchPortId
		};
		private static readonly ConditionalWeakTable<Port, TrainCar> Owners =
			new ConditionalWeakTable<Port, TrainCar>();
		private static readonly ConditionalWeakTable<GameObject, HandbrakeFeeder[]> Handbrakes =
			new ConditionalWeakTable<GameObject, HandbrakeFeeder[]>();

		[ThreadStatic] public static string PortSource;

		public static string Side => Te3Net.IsAuthority ? "host" : "client";
		public static bool WatchesPort(string id) => id != null && Inputs.Contains(id);
		internal static bool UsesReliableCommands(Port port, out TrainCar car) =>
			Owners.TryGetValue(port, out car) && car != null && Te3Sections.Behavior(car)?.ValveActive == true;

		internal static void RegisterPorts(TrainCar car, Dictionary<string, FastPort> ports)
		{
			foreach (var entry in ports)
			{
				if (WatchesPort(entry.Key) && entry.Value.Target is Port port)
				{
					Owners.Remove(port);
					Owners.Add(port, car);
				}
			}
		}

		internal static void TracePort(Port port, float next)
		{
			if (!Te3Net.MultiplayerActive || !WatchesPort(port.id)
				|| Math.Abs(next - port.Value) < 0.0001f || !Owners.TryGetValue(port, out TrainCar car) || !car)
				return;
			TE3Log.WriteFile("MP-INPUT", $"{Side} [{car.ID}] {port.id} {port.Value:F4}->{next:F4}"
				+ $" source={PortSource ?? "local/sim"} player={Te3Net.LocalPlayerId}");
			if (Te3Net.IsClient && PortSource == null && PlayerManager.Car == car
				&& Te3Net.CommandForPort(port.id) is Te3CabCommand command
				&& command != Te3CabCommand.CombineCock && UsesReliableCommands(port, out _))
			{
				try
				{
					if (Te3Net.IsPositionCommand(command))
					{
						int scale = command == Te3CabCommand.TrainBrake ? 6 : 2;
						int position = Mathf.RoundToInt(Mathf.Clamp01(next) * scale);
						if (position != Mathf.RoundToInt(Mathf.Clamp01(port.Value) * scale))
							Te3Net.HandleAdapter?.SendCabPosition(car, command, (byte)position);
					}
					else if ((port.Value > 0.5f) != (next > 0.5f))
						Te3Net.HandleAdapter?.SendCabButton(car, command, next > 0.5f);
				}
				catch (Exception ex)
				{
					TE3Log.WriteFile("MP-COMMAND", $"client [{car.ID}] {command}: ошибка отправки: {ex.Message}");
				}
			}
		}

		public static void TraceHandbrake(TrainCar car, ushort netId, uint revision)
		{
			var brakes = car.brakeSystem;
			if (brakes == null || !brakes.hasHandbrake)
				return;
			TE3Log.WriteFile("MP-HANDBRAKE", $"{Side} [{car.ID}] net={netId} rev={revision}"
				+ $" loaded={car.IsInteriorLoaded} position={brakes.handbrakePosition:F3} brakingFactor={brakes.brakingFactor:F3}"
				+ $" cabin={FindHandbrake(car.loadedInterior, brakes.handbrakePosition)}"
				+ $" exterior={FindHandbrake(car.loadedExternalInteractables, brakes.handbrakePosition)}");
		}

		private static string FindHandbrake(GameObject root, float brakePosition)
		{
			if (!root)
				return "unloaded";
			var feeders = Handbrakes.GetValue(root, item => item.GetComponentsInChildren<HandbrakeFeeder>(true));
			foreach (var feeder in feeders)
				if (feeder && feeder.control)
				{
					float lever = feeder.control.Value;
					return feeder.name + "=" + lever.ToString("F3")
						+ (Mathf.Abs(lever - brakePosition) > 0.01f ? " mismatch" : "");
				}
			return feeders.Length == 0 ? "no feeder" : "not bound (" + feeders.Length + ")";
		}

		[HarmonyPatch(typeof(BrakeSystem), nameof(BrakeSystem.SetHandbrakePosition))]
		private static class HandbrakeChange
		{
			private static void Prefix(BrakeSystem __instance, out float __state) =>
				__state = __instance.handbrakePosition;

			private static void Postfix(BrakeSystem __instance, bool forced, float __state)
			{
				if (!Te3Net.MultiplayerActive || __instance.handbrakePosition == __state)
					return;
				TrainCar car = __instance.GetComponentInParent<TrainCar>();
				if (Te3Sections.IsTe3(car))
					TE3Log.WriteFile("MP-HANDBRAKE", $"{Side} [{car.ID}] change {__state:F3}->{__instance.handbrakePosition:F3}"
						+ $" forced={forced} source={PortSource ?? "local/sim"}");
			}
		}
	}
}
