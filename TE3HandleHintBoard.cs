using System;
using System.Collections.Generic;
using UnityEngine;

namespace TE3Logic
{
	// Табличка подсказок при извлечённой рукоятке.
	// Показывается только в кабине игрока (PlayerManager.Car),
	// если хотя бы одна из двух рукояток (реверсор или 367)
	// не в гнезде ИЛИ рукоятка 367 вставлена, но стопорный замок
	// не зафиксирован (давление в ТМ ниже порога). Исчезает, когда
	// обе рукоятки вставлены и зафиксированы.
	//
	// Визуал: полупрозрачный серый фон, светлозелёный текст,
	// левый верхний угол экрана.
	public static class TE3HandleHintBoard
	{
		private const float PanelX = 10f;
		private const float PanelY = 10f;
		private const float PanelWidth = 900f;
		private const float LineHeight = 22f;
		private const float Padding = 8f;

		private static readonly Color BgColor = new Color(0.15f, 0.15f, 0.15f, 0.75f);
		private static readonly Color TextColor = new Color(0.7f, 1f, 0.7f);

		private static GUIStyle _boxStyle;
		private static GUIStyle _labelStyle;
		private static Texture2D _bgTex;
		private static bool _stylesReady;

		private static bool UpdaterRunning = false;

		public static void EnsureUpdater()
		{
			if (UpdaterRunning) return;
			var go = new GameObject("TE3HandleHintBoard");
			go.hideFlags = HideFlags.HideAndDontSave;
			go.AddComponent<TE3HandleHintBoardUpdater>();
			UnityEngine.Object.DontDestroyOnLoad(go);
			UpdaterRunning = true;
		}

		public static void StopUpdater()
		{
			var go = GameObject.Find("TE3HandleHintBoard");
			if (go != null)
				UnityEngine.Object.Destroy(go);
			UpdaterRunning = false;
		}

		private static void EnsureStyles()
		{
			if (_stylesReady) return;
			_bgTex = new Texture2D(1, 1);
			_bgTex.SetPixel(0, 0, BgColor);
			_bgTex.Apply();

			_boxStyle = new GUIStyle(GUI.skin.box);
			_boxStyle.normal.background = _bgTex;
			_boxStyle.border = new RectOffset(0, 0, 0, 0);

			_labelStyle = new GUIStyle(GUI.skin.label);
			_labelStyle.normal.textColor = TextColor;
			_labelStyle.wordWrap = true;

			_stylesReady = true;
		}

		// Удобная обёртка: рукоятка 367 полностью зафиксирована (стопор зажимает вал).
		public static bool CutoutHandleFullyInstalled(TrainCar target)
		{
			DetachableHandle handle = DetachableHandle.Find(target, DetachableHandle.Kind.BrakeCutout);
			return handle != null && handle.IsFullyInstalled;
		}

		// Нужно ли показывать табличку для данной кабины.
		public static bool ShouldShow(TrainCar car)
		{
			if (!Te3Sections.IsTe3(car) || car != PlayerManager.Car || car.loadedInterior == null)
				return false;

			bool revInstalled = DetachableHandle.Find(car, DetachableHandle.Kind.Reverser)?.Installed == true;
			var cutoutHandle = DetachableHandle.Find(car, DetachableHandle.Kind.BrakeCutout);
			bool cutoutInstalled = cutoutHandle != null && cutoutHandle.Installed;
			bool cutoutFullyLocked = cutoutHandle != null && cutoutHandle.IsFullyInstalled;

			return (Te3Net.WantsHandle(DetachableHandle.Kind.Reverser) && !revInstalled)
				|| (Te3Net.WantsHandle(DetachableHandle.Kind.BrakeCutout) && (!cutoutInstalled || !cutoutFullyLocked));
		}

		// Собирает строки подсказок. Только о рукоятке реверсора и рукоятке блокировки 367.
		public static void GetLines(TrainCar car, List<string> lines)
		{
			if (lines == null) return;
			lines.Clear();
			if (!Te3Sections.IsTe3(car)) return;

			bool revInstalled = DetachableHandle.Find(car, DetachableHandle.Kind.Reverser)?.Installed == true;
			var cutoutHandle = DetachableHandle.Find(car, DetachableHandle.Kind.BrakeCutout);
			bool cutoutInstalled = cutoutHandle != null && cutoutHandle.Installed;
			bool cutoutFullyLocked = cutoutHandle != null && cutoutHandle.IsFullyInstalled;

			string keyRev = ActionKeyName(DetachableHandle.Kind.Reverser);
			string keyCut = ActionKeyName(DetachableHandle.Kind.BrakeCutout);

			if (Te3Net.WantsHandle(DetachableHandle.Kind.Reverser) && !revInstalled)
			{
				lines.Add("Реверсор заблокирован: рукоятка извлечена из гнезда — подойдите к гнезду и нажмите [" + keyRev + "] для установки");
				lines.Add("(Reverser locked: handle is out of the socket - look at the socket and press [" + keyRev + "] to insert)");
			}

			if (Te3Net.WantsHandle(DetachableHandle.Kind.BrakeCutout) && !cutoutInstalled)
			{
				lines.Add("Ручка 367 извлечена: клапан 395 не имеет пневматического мастера — магистраль не заряжается. Вставьте её [" + keyCut + "] и переведите рычаг C_Cutcout в OPEN");
				lines.Add("(Cutout handle is out: the 395 valve has no pneumatic master - the brake pipe will not charge. Insert it ([" + keyCut + "]) and set the C_Cutcout lever to OPEN)");
			}
			else if (Te3Net.WantsHandle(DetachableHandle.Kind.BrakeCutout) && !cutoutFullyLocked)
			{
				lines.Add("Рукоятка 367 вставлена, стопор отпущен. Для зарядки ТМ переведите рычаг 367 в OPEN.");
				lines.Add("(Cutout handle inserted, stopper released. Set the 367 lever to OPEN to charge the brake pipe.)");
			}
		}

		private static string ActionKeyName(DetachableHandle.Kind kind)
		{
			if (Main.Settings == null) return "?";

			KeyCode[] keys;
			int idx;
			if (kind == DetachableHandle.Kind.BrakeCutout)
			{
				keys = new KeyCode[] { KeyCode.F7, KeyCode.E, KeyCode.F, KeyCode.R, KeyCode.Q, KeyCode.G, KeyCode.X };
				idx = Main.Settings.BrakeHandleInteractKey;
			}
			else
			{
				keys = new KeyCode[] { KeyCode.F10, KeyCode.E, KeyCode.F, KeyCode.R, KeyCode.Q, KeyCode.G, KeyCode.X };
				idx = Main.Settings.HandleInteractKey;
			}

			idx = Mathf.Clamp(idx, 0, keys.Length - 1);
			return keys[idx].ToString();
		}

		public static void OnGUIGlobal()
		{
			var car = PlayerManager.Car;
			if (!ShouldShow(car)) return;
			if (!_stylesReady) EnsureStyles();

			var lines = new List<string>(4);
			GetLines(car, lines);
			if (lines.Count == 0) return;

			// Вычисляем реальную высоту каждой строки с учётом переноса слов (wordWrap).
			float contentWidth = PanelWidth - Padding * 2f;
			float totalHeight = Padding * 2f;
			var lineHeights = new float[lines.Count];
			for (int i = 0; i < lines.Count; i++)
			{
				lineHeights[i] = _labelStyle.CalcHeight(new GUIContent(lines[i]), contentWidth);
				totalHeight += lineHeights[i];
			}

			GUI.Box(new Rect(PanelX, PanelY, PanelWidth, totalHeight), "", _boxStyle);

			float y = PanelY + Padding;
			for (int i = 0; i < lines.Count; i++)
			{
				GUI.Label(new Rect(PanelX + Padding, y, contentWidth, lineHeights[i]), lines[i], _labelStyle);
				y += lineHeights[i];
			}
		}

		private sealed class TE3HandleHintBoardUpdater : MonoBehaviour
		{
			private void OnGUI()
			{
				TE3HandleHintBoard.OnGUIGlobal();
			}
		}
	}
}
