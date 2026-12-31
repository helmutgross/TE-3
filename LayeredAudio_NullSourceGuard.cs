using System;
using System.Collections.Generic;
using HarmonyLib;

namespace TE3Logic
{
	// Игра падает NullReferenceException в LayeredAudio.Awake/Reset, если у
	// компонента есть слои без AudioSource (layer.source == null). При входе в
	// вагон это роняет TrainCar.Start (InitAudio => LayeredAudioPortReader.Init
	// => LayeredAudio.Reset), из-за чего наш постфикс TrainCar.Start не успевает
	// прикрепить кран 395. Патч отфильтровывает сломанные слои.
	[HarmonyPatch(typeof(LayeredAudio), "Awake")]
	internal static class LayeredAudio_Awake_NullSourceGuard
	{
		public static void Prefix(LayeredAudio __instance)
		{
			__instance.layers = LayeredAudioNullSourceGuard.Filter(__instance.layers);
		}
	}

	[HarmonyPatch(typeof(LayeredAudio), "Reset")]
	internal static class LayeredAudio_Reset_NullSourceGuard
	{
		public static void Prefix(LayeredAudio __instance)
		{
			__instance.layers = LayeredAudioNullSourceGuard.Filter(__instance.layers);
		}
	}

	internal static class LayeredAudioNullSourceGuard
	{
		public static LayeredAudio.Layer[] Filter(LayeredAudio.Layer[] layers)
		{
			if (layers == null || layers.Length == 0)
			{
				return layers;
			}
			bool anyBroken = false;
			List<LayeredAudio.Layer> valid = new List<LayeredAudio.Layer>(layers.Length);
			for (int i = 0; i < layers.Length; i++)
			{
				LayeredAudio.Layer layer = layers[i];
				if (layer != null && layer.source != null)
				{
					valid.Add(layer);
				}
				else
				{
					anyBroken = true;
				}
			}
			return anyBroken ? valid.ToArray() : layers;
		}
	}
}
