using HarmonyLib;
using LocoSim.Implementations;
using UnityEngine;

namespace TE3Logic
{
	// Точка перехвата тяги — та же, что в старой версии мода.
	//
	// Порядок в постфиксе жёсткий: сначала свой момент поверх штатного
	// (TractionMotorSet.Tick уже посчитал ванильное значение, наше остаётся
	// последним и уходит на колёса через редуктор штатным путём, а не в обход их),
	// затем паспортный ограничитель скорости (действует только выше предела).
	// Вызов InjectTorqueToMotorSets здесь обязателен: без него при
	// включённой своей тяге ваниль задавлена нулевыми лимитами, а наш момент
	// не пишет nikto — локомотив стоит с током и напряжением (тики=0).
	// Ниже предела ограничитель молчит, и ванильная цепь при выключенной
	// своей тяге работает как настроена в CCL.
	[HarmonyPatch(typeof(TractionMotorSet), "Tick")]
	public static class TractionMotorSet_Tick_Patch
	{
		public static void Prefix(TractionMotorSet __instance)
		{
			FieldSteps.ApplyMotorCutouts(__instance);
		}

		public static void Postfix(TractionMotorSet __instance)
		{
			TractionOverride.InjectTorqueToMotorSets();
			var limiters = Te3SpeedLimiter.LiveSections;
			for (int i = 0; i < limiters.Count; i++)
			{
				var limiter = limiters[i];
				if (limiter != null)
				{
					limiter.ApplySpeedLimiterTorque();
				}
			}
		}
	}
}
