using System;
using System.Reflection;
using DV.Simulation.Brake;
using HarmonyLib;

namespace TE3Logic
{
	// Штатное предупреждение о негерметичности ТС на ТЭ-3 бессмысленно:
	// состояние пневматики полностью переписано краном 395.
	[HarmonyPatch(typeof(BrakeWarningChecker))]
	internal static class BrakeWarningChecker_SME_Patch
	{
		private static readonly FieldInfo TrainCarField = typeof(BrakeWarningChecker).GetField("trainCar", BindingFlags.Instance | BindingFlags.NonPublic);

		private static readonly MethodInfo ConnectivityMismatchMethod = typeof(BrakeWarningChecker).GetMethod("CheckConnectivityMismatchCondition", BindingFlags.Instance | BindingFlags.NonPublic);

		private const float HandbrakeDeadzone = 0.1f;

		private static bool AnyHandbrakeApplied(Brakeset brakeset, float threshold)
		{
			if (brakeset == null || brakeset.cars == null || brakeset.cars.Count == 0)
			{
				return false;
			}
			for (int i = 0; i < brakeset.cars.Count; i++)
			{
				BrakeSystem bs = brakeset.cars[i];
				if (bs != null && bs.handbrakePosition > threshold)
				{
					return true;
				}
			}
			return false;
		}

		[HarmonyPatch("CheckWarningConditions")]
		[HarmonyPrefix]
		private static bool CheckWarningConditionsPrefix(BrakeWarningChecker __instance, ref bool __result)
		{
			if (!DV.Globals.G.GameParams.BrakeWarningsAllowed)
			{
				__result = false;
				return false;
			}
			TrainCar trainCar = TrainCarField.GetValue(__instance) as TrainCar;
			if (trainCar == null)
			{
				return true;
			}
			TE3_395_Behavior valve = trainCar.GetComponent<TE3_395_Behavior>();
			if (valve == null || !valve.ValveActive)
			{
				return true;
			}
			Brakeset brakeset = trainCar.brakeSystem != null ? trainCar.brakeSystem.brakeset : null;
			bool locoOk;
			if (!valve.IsSmeConsist)
			{
				locoOk = valve.CutoutOpen;
			}
			else if (!valve.IsSmeSchemeAssembled)
			{
				locoOk = false;
			}
			else
			{
				locoOk = true;
			}
			bool brakesetOk = brakeset != null
				&& !brakeset.isLeaking
				&& !AnyHandbrakeApplied(brakeset, HandbrakeDeadzone)
				&& brakeset.numEnabledTrainBrakeValves == 1;
			if (brakesetOk && ConnectivityMismatchMethod != null)
			{
				brakesetOk = !(bool)ConnectivityMismatchMethod.Invoke(__instance, null);
			}
			__result = !(brakesetOk && locoOk);
			return false;
		}
	}
}
