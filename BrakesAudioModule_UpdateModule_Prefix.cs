using DV.ModularAudioCar;
using HarmonyLib;

namespace TE3Logic
{
	// Глушим штатный звуковой модуль пневматики на ТЭ-3 — звук крана 395
	// идёт из TE3AudioManager.
	[HarmonyPatch(typeof(BrakesAudioModule), "UpdateModule")]
	public static class BrakesAudioModule_UpdateModule_Prefix
	{
		public static bool Prefix(BrakesAudioModule __instance)
		{
			return !TE3PatchCache.IsUnderTE3Hierarchy(__instance.transform);
		}
	}
}
