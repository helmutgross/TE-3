using System;
using System.Runtime.CompilerServices;
using DV.MultipleUnit;
using DV.Simulation.Controllers;
using HarmonyLib;

namespace TE3Logic
{
	internal static class Te3MuGuard
	{
		private sealed class ControlCar
		{
			public TrainCar Car;
		}

		private static readonly ConditionalWeakTable<OverridableBaseControl, ControlCar> controlCars =
			new ConditionalWeakTable<OverridableBaseControl, ControlCar>();

		[ThreadStatic]
		internal static int ConnectingCables;

		internal static bool HasLocalCabControls(OverridableBaseControl control)
		{
			if (control == null)
				return false;

			var cached = controlCars.GetValue(control, _ => new ControlCar());
			if (cached.Car == null)
			{
				cached.Car = Traverse.Create(control).Field("car").GetValue<TrainCar>()
					?? control.GetComponentInParent<TrainCar>();
			}
			return Te3Sections.IsTe3(cached.Car) && Te3Sections.Behavior(cached.Car)?.ValveActive == true;
		}
	}

	[HarmonyPatch(typeof(OverridableBaseControl), "MUOverride")]
	internal static class Te3MuOverridePatch
	{
		private static bool Prefix(OverridableBaseControl __instance)
		{
			return !Te3MuGuard.HasLocalCabControls(__instance);
		}
	}

	// Cab ports are also written directly by the game's connection routine.
	[HarmonyPatch(typeof(MultipleUnitCable), nameof(MultipleUnitCable.Connect))]
	internal static class Te3MuCableConnectPatch
	{
		private static void Prefix()
		{
			Te3MuGuard.ConnectingCables++;
		}

		private static Exception Finalizer(Exception __exception)
		{
			Te3MuGuard.ConnectingCables--;
			return __exception;
		}
	}

	[HarmonyPatch(typeof(OverridableBaseControl), nameof(OverridableBaseControl.Set))]
	internal static class Te3MuConnectControlsPatch
	{
		private static bool Prefix(OverridableBaseControl __instance)
		{
			return Te3MuGuard.ConnectingCables == 0 || !Te3MuGuard.HasLocalCabControls(__instance);
		}
	}
}
