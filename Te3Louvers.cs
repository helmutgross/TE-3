using System;
using System.Collections.Generic;
using UnityEngine;

namespace TE3Logic
{
	// Жалюзи следуют команде привода за 6 с. Геометрия выяснена
	// разведкой (Te3CoolingProbe): origin у всех створок группы ОБЩИЙ,
	// положение каждой створки задано смещением геометрии внутри меша.
	// Поэтому простой поворот localRotation уедет из гнезда — позиция
	// компенсируется так, чтобы точка петли стояла на месте:
	//
	//   pos = R(анимации)·(pos0 − c) + c,   rot = R(анимации)·rot0,
	//   где c — точка петли (ребро длинной стороны), а всё считается
	//   в ЛОКАЛЬНЫХ координатах родителя группы: смещение вагона
	//   (подсадка рессор, люфт сцепки) на результат не влияет.
	//
	// Ось и ребро выбираются автоматически из mesh.bounds створки:
	//   длинная ось меша   = ось вращения;
	//   средняя ось меша   = ширина, её ребро (знак EdgeSign) = петля.
	//
	// Если группа крутится не в ту сторону или вокруг не того ребра —
	// правятся ТОЛЬКО константы OpenAngle*/EdgeSign* вверху файла.
	public class Te3Louvers : MonoBehaviour
	{
		private const string LogTag = "ЖАЛУЗИ";

		// ---- Настройка визуального теста (правятся руками) --------------
		// Угол: знак = направление «открытия», модуль = полный ход.
		private const float OpenAngleUpper = 50f;   // za1..31, ZhVerh
		private const float OpenAngleLeft = 50f;    // zz1..13, ZhLeft
		private const float OpenAngleRight = -50f;  // z1..13, ZhRight
		// Ребро-петля: сторона ШИРОКОЙ оси меша, вокруг которой вращаем.
		// Меняется на ±1, если створка уходит «на изнанку».
		private const float EdgeSignUpper = -1f;
		private const float EdgeSignLeft = -1f;
		private const float EdgeSignRight = -1f;
		// -----------------------------------------------------------------

		private const float AnimSeconds = Te3CoolingAuto.TravelTime;
		private const float RetryInterval = 5f;
		private const int MaxAttempts = 240;

		private static int instanceCount;

		private TE3_395_Behavior behavior;
		private string logTag;
		private Group[] groups;
		private int attempts;
		private float nextTry;
		private bool ready;

		private class Group
		{
			public byte command;
			public string prefix;
			public int count;
			public float openAngle;
			public float edgeSign;

			public bool meshFound;
			public Transform[] blades;
			// Всё хранится в ЛОКАЛЬНЫХ координатах родителя группы
			// (ZhalVerh/ZhalLeft/ZhalRight): подсадка рессор и люфт сцепки
			// после спавна смещали вагон, а петля была запомнена в мире —
			// на второй секции это давало боковой увод створок при открытии.
			public Vector3[] baseLocalPos;
			public Quaternion[] baseLocalRot;
			public Vector3[] hingeLocal;
			public Vector3[] axisLocal;
			public int skipCount;

			public float anim;
			public float applied;
			public float target;
			// Зона цели для лога: 0 закрыты, 1 частично, 2 полностью.
			// Лог только при смене зоны — иначе непрерывная openness от
			// автоматики спамила бы каждый кадр.
			public int zone;
		}

		private void Awake()
		{
			behavior = GetComponent<TE3_395_Behavior>();
			logTag = LogTag + "#" + (++instanceCount);
			groups = new Group[]
			{
				NewGroup(Te3CoolingAuto.Upper, "za", 31,
					OpenAngleUpper, EdgeSignUpper),
				NewGroup(Te3CoolingAuto.Left, "zz", 13,
					OpenAngleLeft, EdgeSignLeft),
				NewGroup(Te3CoolingAuto.Right, "z", 13,
					OpenAngleRight, EdgeSignRight),
			};
		}

		private static Group NewGroup(byte command, string prefix,
			int count, float angle, float edgeSign)
		{
			Group group = new Group();
			group.command = command;
			group.prefix = prefix;
			group.count = count;
			group.openAngle = angle;
			group.edgeSign = edgeSign;
			group.blades = new Transform[count];
			group.baseLocalPos = new Vector3[count];
			group.baseLocalRot = new Quaternion[count];
			group.hingeLocal = new Vector3[count];
			group.axisLocal = new Vector3[count];
			return group;
		}

		private void Update()
		{
			if (behavior == null)
			{
				return;
			}
			float now = Time.time;
			if (!ready && now >= nextTry)
			{
				nextTry = now + RetryInterval;
				attempts++;
				TrySetup();
				if (ready)
				{
					TE3Log.Write(logTag, "тест жалюзи готов (попытка "
						+ attempts + ")");
				}
				else if (attempts >= MaxAttempts)
				{
					ready = true;
					TE3Log.Write(logTag, "тест жалюзи: попытки прекращены");
				}
			}
			if (!ready)
			{
				return;
			}
			byte cooling = behavior.SectionCoolingState;
			for (int g = 0; g < groups.Length; g++)
			{
				Group group = groups[g];
				float want = (cooling & group.command) != 0 ? 1f : 0f;
				int zone = want > 0f ? 1 : 0;
				if (zone != group.zone)
				{
					group.zone = zone;
					TE3Log.Write(logTag, "группа " + group.prefix + ": "
						+ (zone == 0 ? "закрытие" : "открытие (" + group.openAngle + "°)"));
				}
				group.target = want;
				Animate(group);
			}
		}

		// ------------------------------------------------------------------
		// Захват створок и вычисление петли
		// ------------------------------------------------------------------

		private void TrySetup()
		{
			bool allFound = true;
			for (int g = 0; g < groups.Length; g++)
			{
				if (!groups[g].meshFound)
				{
					allFound &= TryFindMeshes(groups[g]);
				}
			}
			if (!allFound)
			{
				return;
			}
			for (int g = 0; g < groups.Length; g++)
			{
				Capture(groups[g]);
				Group group = groups[g];
				TE3Log.Write(logTag, "группа " + group.prefix + ": "
					+ (group.count - group.skipCount) + "/" + group.count
					+ " створок, ось=Лок."
					+ AxisName(group) + " петля=ребро Лок."
					+ WidthName(group) + "(" + group.edgeSign
					+ ") угол=" + group.openAngle + "°"
					+ (group.skipCount > 0
						? " пропущено=" + group.skipCount : ""));
			}
			ready = true;
		}

		private bool TryFindMeshes(Group group)
		{
			Dictionary<string, Transform> wanted =
				new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
			for (int i = 1; i <= group.count; i++)
			{
				wanted[group.prefix + i] = null;
			}
			Transform[] all = GetComponentsInChildren<Transform>(true);
			foreach (Transform t in all)
			{
				if (t != null && wanted.ContainsKey(t.name))
				{
					wanted[t.name] = t;
				}
			}
			bool complete = true;
			for (int i = 1; i <= group.count; i++)
			{
				Transform blade;
				if (wanted.TryGetValue(group.prefix + i, out blade)
					&& blade != null)
				{
					group.blades[i - 1] = blade;
				}
				else
				{
					complete = false;
				}
			}
			return complete;
		}

		// Снимок исходной позы и вычисление петли по mesh.bounds: длинная
		// ось меша — ось вращения, ребро по средней оси (знак edgeSign) —
		// точка, вокруг которой створка ходит и должна остаться на месте.
		private void Capture(Group group)
		{
			group.meshFound = true;
			for (int i = 0; i < group.count; i++)
			{
				Transform t = group.blades[i];
				if (t == null)
				{
					group.skipCount++;
					continue;
				}
				MeshFilter filter = t.GetComponent<MeshFilter>();
				if (filter == null || filter.sharedMesh == null)
				{
					group.skipCount++;
					TE3Log.Write(logTag, "створка " + t.name
							+ ": нет MeshFilter, пропущена");
					continue;
				}
				Bounds mb = filter.sharedMesh.bounds;
				Vector3 size = mb.size;
				int longAxis = 0;
				int thinAxis = 0;
				if (size.y >= size.x && size.y >= size.z)
				{
					longAxis = 1;
					thinAxis = size.x <= size.z ? 0 : 2;
				}
				else if (size.x >= size.z)
				{
					longAxis = 0;
					thinAxis = size.z <= size.y ? 2 : 1;
				}
				else
				{
					longAxis = 2;
					thinAxis = size.y <= size.x ? 1 : 0;
				}
				int widthAxis = 3 - longAxis - thinAxis;

				Vector3 center = mb.center;
				center[widthAxis] += group.edgeSign * size[widthAxis] * 0.5f;

				Transform parent = t.parent;
				if (parent == null)
				{
					group.skipCount++;
					TE3Log.Write(logTag, "створка " + t.name
							+ ": нет родителя, пропущена");
					continue;
				}
				group.baseLocalPos[i] = t.localPosition;
				group.baseLocalRot[i] = t.localRotation;
				group.hingeLocal[i] = parent.InverseTransformPoint(
					t.TransformPoint(center));
				Vector3 axis = parent.InverseTransformDirection(
					t.rotation * AxisUnit(longAxis));
				group.axisLocal[i] = axis.sqrMagnitude > 0.0001f
					? axis.normalized : Vector3.up;
			}
		}

		private void Animate(Group group)
		{
			float delta = group.target - group.anim;
			if (Mathf.Abs(delta) < 0.0001f)
			{
				return;
			}
			float step = Time.deltaTime / AnimSeconds;
			if (delta > 0f)
			{
				group.anim = Mathf.Min(group.target, group.anim + step);
			}
			else
			{
				group.anim = Mathf.Max(group.target, group.anim - step);
			}
			if (Mathf.Abs(group.anim - group.applied) < 0.0005f)
			{
				return;
			}
			group.applied = group.anim;
			float angle = group.openAngle * group.anim;
			for (int i = 0; i < group.count; i++)
			{
				Transform t = group.blades[i];
				if (t == null)
				{
					continue;
				}
				Quaternion deltaRot = Quaternion.AngleAxis(angle,
					group.axisLocal[i]);
				t.localRotation = deltaRot * group.baseLocalRot[i];
				t.localPosition = deltaRot * (group.baseLocalPos[i]
					- group.hingeLocal[i]) + group.hingeLocal[i];
			}
		}

		private static Vector3 AxisUnit(int axis)
		{
			return axis == 0 ? Vector3.right
				: axis == 1 ? Vector3.up : Vector3.forward;
		}

		private static string AxisName(Group group)
		{
			// Длинная ось группы: по первой непропущенной створке.
			for (int i = 0; i < group.count; i++)
			{
				if (group.blades[i] == null)
				{
					continue;
				}
				MeshFilter filter = group.blades[i].GetComponent<MeshFilter>();
				if (filter == null || filter.sharedMesh == null)
				{
					continue;
				}
				Vector3 size = filter.sharedMesh.bounds.size;
				int longAxis = size.y >= size.x && size.y >= size.z ? 1
					: size.x >= size.z ? 0 : 2;
				return longAxis == 0 ? "X" : longAxis == 1 ? "Y" : "Z";
			}
			return "?";
		}

		private static string WidthName(Group group)
		{
			for (int i = 0; i < group.count; i++)
			{
				if (group.blades[i] == null)
				{
					continue;
				}
				MeshFilter filter = group.blades[i].GetComponent<MeshFilter>();
				if (filter == null || filter.sharedMesh == null)
				{
					continue;
				}
				Vector3 size = filter.sharedMesh.bounds.size;
				int longAxis = size.y >= size.x && size.y >= size.z ? 1
					: size.x >= size.z ? 0 : 2;
				int thinAxis = longAxis == 1
					? (size.x <= size.z ? 0 : 2)
					: longAxis == 0
						? (size.z <= size.y ? 2 : 1)
						: (size.y <= size.x ? 1 : 0);
				int widthAxis = 3 - longAxis - thinAxis;
				return widthAxis == 0 ? "X" : widthAxis == 1 ? "Y" : "Z";
			}
			return "?";
		}
	}
}
