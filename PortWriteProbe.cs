using System;
using System.Diagnostics;
using System.Text;
using HarmonyLib;
using LocoSim.Implementations;
using UnityEngine;

namespace TE3Logic
{
	// Временная диагностика «кто пишет реверсор».
	//
	// Все записи в порт реверсора проходят через Port.Value (сеттер свойства):
	//   - рычаг кабины      InteractablePortFeeder.OnControlChanged -> port.ExternalValueUpdate
	//   - MU-цепь игры      OverridableBaseControl.Set -> controlPort.ExternalValueUpdate
	//   - наш мод           FastPort.Set -> PropertyInfo Value
	// Стеком вызова видно, кто именно писал, когда рукоятка «не держит»
	// позицию или сразу возвращается в нейтраль.
	//
	// Постфикс висит на самом горячем пути игры (Port.Value), поэтому:
	//   - при выключенном подробном логе выходит по одному чтению bool;
	//   - при включенном пишет не чаще одного раза в секунду на секцию.
	[HarmonyPatch(typeof(Port), "set_Value")]
	public static class Port_Set_Value_Patch
	{
		private static float nextLog = -100f;

		private static bool Prefix(Port __instance, float value)
		{
			if (Te3Net.MultiplayerActive && Te3MpDiagnostics.PortSource == "base MP rx"
				&& Te3Net.CommandForPort(__instance.id) is Te3CabCommand command
				&& Te3MpDiagnostics.UsesReliableCommands(__instance, out TrainCar car)
				&& (Te3Net.IsAuthority || Te3Net.IsPositionCommand(command) || PlayerManager.Car == car))
				return false;
			Te3MpDiagnostics.TracePort(__instance, value);
			var recipient = Te3Net.NetworkGaugeRecipient;
			return recipient == null || !recipient.TryReceiveBrakeGauge(__instance, value);
		}

		public static void Postfix(Port __instance, float value)
		{
			if (!TE3Log.Verbose)
			{
				return;
			}
			if (__instance == null)
			{
				return;
			}
			string id = __instance.id;
			if (id == null || id.IndexOf("reverser.CONTROL_EXT_IN", StringComparison.OrdinalIgnoreCase) < 0)
			{
				return;
			}
			if (Time.time < nextLog)
			{
				return;
			}
			nextLog = Time.time + 1f;

			StringBuilder sb = new StringBuilder(256);
			sb.Append("порт ").Append(id).Append(" = ").Append(value.ToString("F3")).Append(" | стек:");
			StackTrace st = new StackTrace(true);
			for (int i = 0; i < st.FrameCount && i < 12; i++)
			{
				StackFrame frame = st.GetFrame(i);
				System.Reflection.MethodBase m = frame.GetMethod();
				if (m == null || m.DeclaringType == null)
				{
					continue;
				}
				if (m.DeclaringType == typeof(Port_Set_Value_Patch))
				{
					continue;
				}
				sb.Append(" <- ").Append(m.DeclaringType.Name).Append('.').Append(m.Name);
			}
			TE3Log.Write("ПОРТ-ПРОБА", sb.ToString());
		}
	}
}
