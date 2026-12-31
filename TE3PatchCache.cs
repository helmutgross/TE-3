using System;
using System.Runtime.CompilerServices;
using DV.Simulation.Brake;
using UnityEngine;

namespace TE3Logic
{
	internal static class TE3PatchCache
	{
		private static readonly ConditionalWeakTable<BrakeSystem, TE3_395_Behavior> valves =
			new ConditionalWeakTable<BrakeSystem, TE3_395_Behavior>();
		internal static uint ValveRevision { get; private set; }

		internal static void RegisterValve(BrakeSystem brakeSystem, TE3_395_Behavior valve)
		{
			if (brakeSystem == null || valves.TryGetValue(brakeSystem, out _))
				return;
			valves.Add(brakeSystem, valve);
			ValveRevision++;
		}

		internal static void UnregisterValve(BrakeSystem brakeSystem)
		{
			if (!ReferenceEquals(brakeSystem, null) && valves.Remove(brakeSystem))
				ValveRevision++;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsTE3Name(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return false;
			}
			return name.IndexOf("TE-3", StringComparison.OrdinalIgnoreCase) >= 0
				|| name.IndexOf("TE3", StringComparison.OrdinalIgnoreCase) >= 0
				|| name.IndexOf("TE_3", StringComparison.OrdinalIgnoreCase) >= 0
				|| name.IndexOf("ТЕ3", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		public static bool HasTE3_395Behavior(BrakeSystem brakeSystem)
		{
			return !ReferenceEquals(brakeSystem, null) && valves.TryGetValue(brakeSystem, out _);
		}

		internal static TE3_395_Behavior BrakeValve(BrakeSystem brakeSystem)
		{
			return !ReferenceEquals(brakeSystem, null) && valves.TryGetValue(brakeSystem, out var valve) ? valve : null;
		}

		public static bool IsUnderTE3Hierarchy(Transform transform)
		{
			Transform node = transform;
			while (node != null)
			{
				if (IsTE3Name(node.name))
				{
					return true;
				}
				node = node.parent;
			}
			return false;
		}
	}
}
