using DV.Simulation.Brake;
using HarmonyLib;

namespace TE3Logic
{
	// У ТЭ-3 собственный воздухораспределитель. Вагоны и штатные
	// локомотивы используют свои клапаны с местным давлением ТМ.
	[HarmonyPatch(typeof(BrakeSystem), "SimulateLocoControlValve")]
	public static class BrakeSystem_SimulateLocoControlValve_Patch
	{
		public static bool Prefix(BrakeSystem __instance)
		{
			return !Te3Net.IsAuthority || !TE3PatchCache.HasTE3_395Behavior(__instance);
		}
	}
}
