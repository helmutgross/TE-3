using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LocoSim.Definitions;
using LocoSim.Implementations;

namespace TE3Logic
{
	// Commands from another cab apply during the simulation tick. The port
	// retains the actual cab setting between ticks, when Unity and MP read it.
	[HarmonyPatch(typeof(SimulationFlow), nameof(SimulationFlow.Tick))]
	internal sealed class Te3CabSimulationInputs
	{
		private static readonly ConditionalWeakTable<SimulationFlow, Te3CabSimulationInputs> byFlow =
			new ConditionalWeakTable<SimulationFlow, Te3CabSimulationInputs>();
		private static readonly AccessTools.FieldRef<Port, float> value =
			AccessTools.FieldRefAccess<Port, float>("value");
		private static readonly AccessTools.FieldRef<Port, float> previous =
			AccessTools.FieldRefAccess<Port, float>("prevValue");

		private struct Input
		{
			public Port Port;
			public float Command;
			public float CabValue;
			public float PreviousCabValue;
		}

		private readonly List<Input> inputs = new List<Input>(6);

		public void Bind(SimulationFlow flow)
		{
			byFlow.Remove(flow);
			byFlow.Add(flow, this);
		}

		public void Clear()
		{
			inputs.Clear();
		}

		public void Set(FastPort target, float command)
		{
			if (!(target?.Target is Port port) || port.type != PortType.EXTERNAL_IN)
				return;
			for (int i = 0; i < inputs.Count; i++)
			{
				var input = inputs[i];
				if (input.Port != port)
					continue;
				input.Command = command;
				inputs[i] = input;
				return;
			}
			inputs.Add(new Input { Port = port, Command = command });
		}

		private static void Prefix(SimulationFlow __instance, out Te3CabSimulationInputs __state)
		{
			__state = null;
			if (!Te3Net.IsAuthority || !byFlow.TryGetValue(__instance, out var current) || current.inputs.Count == 0)
				return;
			__state = current;
			for (int i = 0; i < current.inputs.Count; i++)
			{
				var input = current.inputs[i];
				input.CabValue = value(input.Port);
				input.PreviousCabValue = previous(input.Port);
				current.inputs[i] = input;
				value(input.Port) = input.Command;
				previous(input.Port) = input.Command;
			}
		}

		private static Exception Finalizer(Exception __exception, Te3CabSimulationInputs __state)
		{
			if (__state != null)
			{
				foreach (var input in __state.inputs)
				{
					value(input.Port) = input.CabValue;
					previous(input.Port) = input.PreviousCabValue;
				}
			}
			return __exception;
		}
	}
}
