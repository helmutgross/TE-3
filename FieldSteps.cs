using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using DV.Simulation.Cars;
using HarmonyLib;
using LocoSim.Definitions;
using LocoSim.Implementations;
using LocoSim.Implementations.Wheels;
using UnityEngine;

namespace TE3Logic
{
	// Ступени ослабления поля ТЭ-3: ПП, ОП1, ОП2.
	//
	// Игра уже умеет всё, что нужно, — механизм полностью штатный.
	// В TractionMotorSetDefinition есть массив configurations[], где каждый
	// элемент задаёт ослабление возбуждения и пороги перехода, а
	// TractionMotorSet.SimulateTransition (строка 481) сам переключает
	// ступени по оборотам двигателя с гистерезисом:
	//
	//   magneticFluxFactor = reverserReader.Value * motorSetExcitationMultiplier
	//   magneticFlux        = magneticFluxFactor * ampsPerTM
	//   backEmfPerTM        = motorTorqueFactor * magneticFlux * ω
	//
	// То есть поле здесь не «наша выдумка», а поле мотора, и переключение
	// ПП/ОП1/ОП2 должно идти через него. Наша модель лишь показывает
	// результат на приборах.
	//
	// Почему не правка в Unity: ccl_bundle — готовый AssetBundle, и его
	// перепаковка без редактора рискует сломать мод целиком. А массив
	// берётся из определения в конструкторе:
	//
	//   configurations = tmsDef.configurations.Select(...).ToArray();   // :339
	//
	// Значит поле configurations в готовом TractionMotorSet — просто
	// производная от определения. Подменяем её на этапе загрузки, до того
	// как пойдёт первая симуляция, и получаем ровно тот же результат, что
	// дала бы правка в редакторе, но без риска для бандла.
	public static class FieldSteps
	{
		// Паспорт ТЭ-3: ПП = 1,00, ОП1 = 0,53, ОП2 = 0,38.
		private static readonly float[] Excitation = { 1.00f, 0.53f, 0.38f };

		// Пороги перехода задаются в оборотах двигателя, а не в км/ч.
		// Считаются от того, что напряжение на два последовательных ТЭД не
		// должно превысить потолок генератора 820 В, то есть 410 В на ТЭД:
		//
		//   E = kФ · Ф · ω = 410 В,  kФ = 4,7746 В·с/рад
		//   ПП :  ω = 410 / 4,7746            = 85,9 рад/с =  820 об/мин
		//   ОП1:  ω = 410 / (4,7746 · 0,53)  = 162,0 рад/с = 1547 об/мин
		//
		// На колёсах это 36,8 и 69,4 км/ч при редукторе 4,4118 и колесе
		// 1050 мм.
		private static readonly float[] ForwardRpm = { 820f, 1547f, float.PositiveInfinity };
		private static readonly float[] BackwardRpm = { float.NegativeInfinity, 780f, 1470f };

		private static readonly FieldInfo ConfigurationsField =
			typeof(TractionMotorSet).GetField("configurations",
				BindingFlags.Instance | BindingFlags.NonPublic);

		private static readonly Type ConfigType =
			typeof(TractionMotorSet).GetNestedType("ElectricalConfiguration",
				BindingFlags.Public | BindingFlags.NonPublic);

		private static readonly Type ConfigDefType =
			typeof(TractionMotorSetDefinition).GetNestedType("ElectricalConfigurationDefinition",
				BindingFlags.Public | BindingFlags.NonPublic);

		private static readonly Type GroupDefType =
			typeof(TractionMotorSetDefinition).GetNestedType("MotorGroupDefinition",
				BindingFlags.Public | BindingFlags.NonPublic);

		private static readonly Type TransitionType =
			typeof(TractionMotorSetDefinition).GetNestedType("TransitionDefinition",
				BindingFlags.Public | BindingFlags.NonPublic);

		private static readonly FieldInfo MotorIndexesField =
			GroupDefType != null ? GroupDefType.GetField("motorIndexes") : null;

		private static readonly FieldInfo ThresholdValueField =
			TransitionType != null ? TransitionType.GetField("thresholdValue") : null;

		private static readonly FieldInfo ThresholdTypeField =
			TransitionType != null ? TransitionType.GetField("thresholdType") : null;

		private static readonly FieldInfo ForwardField =
			ConfigType != null ? ConfigType.GetField("forwardTransition") : null;

		private static readonly FieldInfo BackwardField =
			ConfigType != null ? ConfigType.GetField("backwardTransition") : null;

		private static readonly FieldInfo GroupsField =
			ConfigType != null ? ConfigType.GetField("motorGroups") : null;

		private static readonly Action<TractionMotorSet> UpdateCharacteristics =
			AccessTools.MethodDelegate<Action<TractionMotorSet>>(
				AccessTools.Method(typeof(TractionMotorSet), "UpdateMotorSetCharacteristics"));
		private static readonly AccessTools.FieldRef<TractionMotorSet, PoweredWheelsManager> PoweredWheels =
			AccessTools.FieldRefAccess<TractionMotorSet, PoweredWheelsManager>("poweredWheelsManager");

		private static readonly string[] CutoutPorts = { "OM1.EXT_IN", "OM2.EXT_IN", "OM3.EXT_IN" };
		internal const string TransitionSwitchPortId = "UprPerehod.EXT_IN";
		private const string MovementPortId = "Dvizenie.EXT_IN";
		private const int AllCutouts = (1 << 3) - 1;
		private static readonly int[][] MotorPairs = { new[] { 0, 5 }, new[] { 1, 2 }, new[] { 3, 4 } };
		private static ConditionalWeakTable<TractionMotorSet, MotorCutouts> sections =
			new ConditionalWeakTable<TractionMotorSet, MotorCutouts>();

		private sealed class MotorCutouts
		{
			public readonly TrainCar Car;
			public readonly FastPort[] Switches = new FastPort[CutoutPorts.Length];
			public readonly FastPort WorkingMotors;
			public readonly Array Configurations;
			public readonly TractionMotorSet.ElectricalConfiguration[] FullFieldOnly;
			public FastPort TransitionSwitch;
			public float NextTransitionSwitchLookup;
			public bool? LastWeakeningAllowed;
			public int Mask = -1;

			public MotorCutouts(TrainCar car, TractionMotorSet.ElectricalConfiguration[] configurations)
			{
				Car = car;
				Configurations = configurations;
				FullFieldOnly = new[] { configurations[0] };
				SimPortReader.TryGet(car, TransitionSwitchPortId, out TransitionSwitch);
				for (int i = 0; i < CutoutPorts.Length; i++)
					SimPortReader.TryGet(car, CutoutPorts[i], out Switches[i]);
				SimPortReader.TryGet(car, "tm.WORKING_TRACTION_MOTORS", out WorkingMotors);
			}
		}

		public static void Shutdown()
		{
			sections = new ConditionalWeakTable<TractionMotorSet, MotorCutouts>();
		}

		public static void ApplyTo(TractionMotorSet set, TrainCar car)
		{
			if (set == null || ConfigurationsField == null || ConfigType == null)
			{
				return;
			}
			// Гибридная схема: префаб всегда паспортный, тумблер OwnTraction
			// выбирает только то, кто считает силу (модель или ванильная
			// цепь). Раньше здесь стоял возврат при выключенной своей тяге,
			// но в бандле лежат те же паспортные значения, так что enforcing
			// ничего не меняет на практике — зато ванильная цепь при
			// OwnTraction=false едет по тем же ступеням, что и модель.
			if (sections.TryGetValue(set, out _))
			{
				return;
			}
			string id = set.id;

			object current = ConfigurationsField.GetValue(set);
			int[][] prefabGroups = CurrentMotorGroups(current);

			try
			{
				var built = new TractionMotorSet.ElectricalConfiguration[Excitation.Length];
				for (int i = 0; i < Excitation.Length; i++)
				{
					object def = MakeConfigDef(MotorPairs, i);
					built[i] = (TractionMotorSet.ElectricalConfiguration)Activator.CreateInstance(ConfigType, def);
				}
				ConfigurationsField.SetValue(set, built);
				sections.Add(set, new MotorCutouts(car, built));
				TE3Log.Write("ПОЛЕ", id + ": ПП=1,00 ОП1=0,53 ОП2=0,38"
					+ ", переходы 820/1547 об/мин ТЭД, гистерезис 780/1470"
					+ ", соединение ТЭД=" + DescribeGroups(MotorPairs)
					+ " (в префабе было " + DescribeGroups(prefabGroups) + ")");
			}
			catch (Exception e)
			{
				TE3Log.Write("ПОЛЕ", "ОШИБКА настройки ступеней поля: "
					+ e.GetType().Name + " " + e.Message);
			}
		}

		internal static bool AllowsWeakening(FastPort transitionSwitch) =>
			transitionSwitch == null || transitionSwitch.Get() >= 0.5f;

		[HarmonyPatch(typeof(TractionMotorSet), "SimulateTransition")]
		private static class TransitionSwitchPatch
		{
			private static void Prefix(TractionMotorSet __instance, ref int ___activeConfigIndex,
				ref int ___pendingConfigIndex, ref bool ___currentDropRequested, Port ___activeConfigReadOut,
				Port ___pendingConfigReadOut, out Array __state)
			{
				__state = null;
				if (!Te3Net.IsAuthority || !sections.TryGetValue(__instance, out var section))
					return;
				if (section.TransitionSwitch == null && Time.unscaledTime >= section.NextTransitionSwitchLookup)
				{
					section.NextTransitionSwitchLookup = Time.unscaledTime + 1f;
					SimPortReader.TryGet(section.Car, TransitionSwitchPortId, out section.TransitionSwitch);
				}
				if (section.TransitionSwitch == null)
					return;
				bool allowed = AllowsWeakening(section.TransitionSwitch);
				if (section.LastWeakeningAllowed != allowed)
				{
					section.LastWeakeningAllowed = allowed;
					TE3Log.WriteFile("ПОЛЕ", $"[{section.Car?.ID}] {TransitionSwitchPortId}="
						+ $"{(allowed ? 1 : 0)} активная_ступень={___activeConfigIndex}"
						+ (allowed ? " автоматические переходы разрешены" : " возврат на ПП"));
				}
				if (allowed)
					return;

				bool hadWeakField = ___activeConfigIndex != 0;
				if (hadWeakField)
				{
					___activeConfigIndex = 0;
					___activeConfigReadOut.Value = 0f;
					UpdateCharacteristics(__instance);
				}
				if (___pendingConfigIndex != 0)
				{
					___pendingConfigIndex = 0;
					___pendingConfigReadOut.Value = 0f;
				}
				___currentDropRequested = false;
				// Штатный метод продолжает обслуживать индикаторы и динамический
				// тормоз, но в этом вызове доступна только ступень ПП.
				__state = section.Configurations;
				ConfigurationsField.SetValue(__instance, section.FullFieldOnly);
			}

			private static Exception Finalizer(TractionMotorSet __instance, Array __state, Exception __exception)
			{
				if (__state != null)
					ConfigurationsField.SetValue(__instance, __state);
				return __exception;
			}
		}

		internal static void ApplyMotorCutouts(TractionMotorSet set)
		{
			if (!Te3Net.IsAuthority || !sections.TryGetValue(set, out var section))
				return;
			int mask = 0;
			for (int i = 0; i < section.Switches.Length; i++)
			{
				if (IsCutOut(section.Switches[i]))
					mask |= 1 << i;
			}
			if (MovementDisabled(section.Car))
				mask = AllCutouts;
			if (mask == section.Mask)
				return;

			var groups = new List<int[]>(MotorPairs.Length);
			for (int i = 0; i < MotorPairs.Length; i++)
			{
				if ((mask & (1 << i)) == 0)
					groups.Add(MotorPairs[i]);
			}
			int[][] activeGroups = groups.ToArray();
			// Меняем ветви без пересоздания ступеней и сброса возбуждения.
			foreach (object config in section.Configurations)
				GroupsField.SetValue(config, activeGroups);
			UpdateCharacteristics(set);

			// Штатный пересчёт не меняет ведущие оси при отключённых отказах.
			// Исключаем отсечённые пары и сохраняем фактические поломки.
			var wheels = PoweredWheels(set);
			if (wheels != null)
			{
				var powered = new List<int>(6);
				if (section.WorkingMotors == null || section.WorkingMotors.Get() > 0f)
				{
					int[] healthy = wheels.GetUndamagedWheelIndexes();
					foreach (int[] pair in activeGroups)
					{
						if (Array.IndexOf(healthy, pair[0]) >= 0 && Array.IndexOf(healthy, pair[1]) >= 0)
							powered.AddRange(pair);
					}
				}
				wheels.SetPoweredWheels(powered.ToArray());
			}
			section.Mask = mask;
		}

		internal static int CountCutouts(TrainCar car)
		{
			int mask = ReadCutoutMask(car);
			int count = 0;
			for (; mask != 0; mask &= mask - 1)
				count++;
			return count;
		}

		internal static bool AllMotorsCutOut(TrainCar car) => ReadCutoutMask(car) == AllCutouts;

		internal static bool MovementDisabled(TrainCar car)
		{
			// Разрешение берём из той же кабины, что задаёт тягу паре.
			TrainCar source = Te3Sections.Behavior(car)?.TractionCommandCab ?? car;
			return SimPortReader.TryGet(source, MovementPortId, out FastPort port) && IsCutOut(port);
		}

		internal static int ReadCutoutMask(TrainCar car)
		{
			int mask = 0;
			for (int i = 0; i < CutoutPorts.Length; i++)
			{
				if (SimPortReader.TryGet(car, CutoutPorts[i], out var port) && IsCutOut(port))
					mask |= 1 << i;
			}
			return mask;
		}

		// В префабе 0 — выключатель разомкнут, 1 — пара ТЭД подключена.
		private static bool IsCutOut(float switchValue) => switchValue <= 0.5f;

		private static bool IsCutOut(FastPort port) => port != null && IsCutOut(port.Get());

		[HarmonyPatch(typeof(DrivingForce))]
		private static class DrivingForceCutout
		{
			private static readonly ConditionalWeakTable<DrivingForce, Port[]> switches =
				new ConditionalWeakTable<DrivingForce, Port[]>();

			// CCL добавляет DrivingForce для traction.TORQUE_IN. Берём омники
			// из того же SimulationFlow, который питает этот компонент.
			[HarmonyPostfix]
			[HarmonyPatch(nameof(DrivingForce.Init))]
			private static void Bind(DrivingForce __instance, TrainCar train, SimulationFlow simFlow)
			{
				switches.Remove(__instance);
				if (!TE3PatchCache.IsTE3Name(train.name))
					return;
				var ports = new Port[CutoutPorts.Length];
				for (int i = 0; i < ports.Length; i++)
				{
					if (!simFlow.TryGetPort(CutoutPorts[i], out ports[i]))
					{
						switches.Add(__instance, Array.Empty<Port>());
						return;
					}
				}
				switches.Add(__instance, ports);
			}

			[HarmonyPrefix]
			[HarmonyPatch("FixedUpdate")]
			private static bool AllowForce(DrivingForce __instance, TrainCar ___train)
			{
				if (!switches.TryGetValue(__instance, out var ports))
					return true;
				if (!MovementDisabled(___train))
				{
					if (ports.Length == 0)
						return true;
					foreach (Port port in ports)
					{
						if (!IsCutOut(port.Value))
							return true;
					}
				}
				__instance.generatedForce = 0f;
				return false;
			}
		}

		private static string DescribeGroups(int[][] groups)
		{
			if (groups == null || groups.Length == 0)
			{
				return "нет";
			}
			string s = "[";
			for (int g = 0; g < groups.Length; g++)
			{
				if (g > 0)
				{
					s += ",";
				}
				s += "[";
				for (int m = 0; m < groups[g].Length; m++)
				{
					if (m > 0)
					{
						s += ",";
					}
					s += groups[g][m];
				}
				s += "]";
			}
			return s + "]";
		}

		// Схему соединения ТЭД берём из того, что уже есть в префабе, чтобы
		// не выдумывать нумерацию двигателей: префаб сам знает, какие ТЭД
		// стоят в какой группе.
		private static int[][] CurrentMotorGroups(object configurations)
		{
			if (configurations == null || GroupsField == null)
			{
				return null;
			}
			Array arr = configurations as Array;
			if (arr == null || arr.Length == 0)
			{
				return null;
			}
			object first = arr.GetValue(0);
			if (first == null)
			{
				return null;
			}
			object groupsObj = GroupsField.GetValue(first);
			int[][] groups = groupsObj as int[][];
			if (groups != null && groups.Length > 0)
			{
				return groups;
			}
			return null;
		}

		private static object MakeConfigDef(int[][] groups, int index)
		{
			object def = Activator.CreateInstance(ConfigDefType);

			// excitationMultiplier — обычное поле, правится напрямую.
			ConfigDefType.GetField("excitationMultiplier").SetValue(def, Excitation[index]);

			// В каждой ветви два последовательно включённых ТЭД.
			Array groupDefs = Array.CreateInstance(GroupDefType, groups.Length);
			for (int g = 0; g < groups.Length; g++)
			{
				object gd = Activator.CreateInstance(GroupDefType);
				MotorIndexesField.SetValue(gd, groups[g]);
				groupDefs.SetValue(gd, g);
			}
			ConfigDefType.GetField("motorGroups").SetValue(def, groupDefs);

			// forwardTransition: переход на ослабление при превышении порога.
			object fwd = Activator.CreateInstance(TransitionType);
			ThresholdValueField.SetValue(fwd, ForwardRpm[index]);
			SetThresholdType(fwd, "TRANSITION_WHEN_ABOVE_THRESHOLD");
			ConfigDefType.GetField("forwardTransition").SetValue(def, fwd);

			// backwardTransition: возврат в поле при снижении ниже порога.
			object bwd = Activator.CreateInstance(TransitionType);
			ThresholdValueField.SetValue(bwd, BackwardRpm[index]);
			SetThresholdType(bwd, "TRANSITION_WHEN_BELOW_THRESHOLD");
			ConfigDefType.GetField("backwardTransition").SetValue(def, bwd);

			return def;
		}

		private static void SetThresholdType(object transition, string name)
		{
			if (ThresholdTypeField == null || ThresholdTypeField.FieldType == null)
			{
				return;
			}
			object value = null;
			foreach (object candidate in Enum.GetValues(ThresholdTypeField.FieldType))
			{
				if (string.Equals(candidate.ToString(), name, StringComparison.Ordinal))
				{
					value = candidate;
					break;
				}
			}
			if (value != null)
			{
				ThresholdTypeField.SetValue(transition, value);
			}
		}
	}
}
