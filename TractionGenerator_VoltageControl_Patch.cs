using HarmonyLib;
using LocoSim.Implementations;

namespace TE3Logic
{
	// Префикс на TractionGenerator.SimulateVoltageControl.
	// Система отказов удалена — генератор не блокируется.
	[HarmonyPatch(typeof(TractionGenerator), "SimulateVoltageControl")]
	public static class TractionGenerator_VoltageControl_Patch
	{
		public static bool Prefix(TractionGenerator __instance)
		{
			return true;
		}
	}
}
