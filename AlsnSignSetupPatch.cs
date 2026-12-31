using System;
using DV.Signs;
using HarmonyLib;
using UnityEngine;

namespace TE3Logic
{
	// Когда стриминг мира добавляет сцену, находим в ней знаки и готовим
	// их коллайдеры для рейкаста АЛСН (запасной источник показаний).
	// Порт из старого мода М62.
	[HarmonyPatch(typeof(Streamer), "AddSceneGO")]
	public static class AlsnSignSetupPatch
	{
		public static void Postfix(GameObject sceneGO)
		{
			if (sceneGO == null)
			{
				return;
			}
			// Исключение внутри постфикса уронило бы вызов Streamer.AddSceneGO
			// — стриминг мира ломался. Держим в try.
			try
			{
				SignDebug[] signs = sceneGO.GetComponentsInChildren<SignDebug>(true);
				for (int i = 0; i < signs.Length; i++)
				{
					TrackIndexer.SetupSign(signs[i]);
				}
			}
			catch (Exception ex)
			{
				TE3Log.Write("ALSN", "знаки не подготовлены: " + ex.GetType().Name);
			}
		}
	}
}
