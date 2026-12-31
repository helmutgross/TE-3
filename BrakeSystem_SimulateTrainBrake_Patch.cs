using DV.Simulation.Brake;
using HarmonyLib;

namespace TE3Logic
{
	// Ванильный BrakeSystem не должен считать поездную тормозную магистраль:
	// на ТЭ-3 её полностью ведёт кран 395.
	[HarmonyPatch(typeof(BrakeSystem), "SimulateTrainBrake")]
	public static class BrakeSystem_SimulateTrainBrake_Patch
	{
		public static bool Prefix(BrakeSystem __instance)
		{
			return !TE3PatchCache.HasTE3_395Behavior(__instance);
		}
	}
}
