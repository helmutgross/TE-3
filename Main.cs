using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityModManagerNet;
using Object = UnityEngine.Object;

namespace TE3Logic
{
	public static class Main
	{
		public static UnityModManager.ModEntry mod;

		public static TE3ModSettings Settings { get; private set; }

		private static Harmony harmony;
		private static GameObject audioManagerGO;

		public static void Log(string message)
		{
			if (mod != null)
			{
				mod.Logger.Log(message);
			}
		}

		public static bool Load(UnityModManager.ModEntry modEntry)
		{
			mod = modEntry;
			BootLog("Load вызван");
			try
			{
				Settings = UnityModManager.ModSettings.Load<TE3ModSettings>(modEntry) ?? new TE3ModSettings();
				Settings.Clamp();
				TE3Log.Init(modEntry.Path, modEntry, Settings.VerboseLog);
				BootLog("лог инициализирован");
				harmony = new Harmony(modEntry.Info.Id);
				harmony.PatchAll(Assembly.GetExecutingAssembly());
				BootLog("Harmony применён");
				TE3Log.Write("MAIN", "Логика крана 395 загружена, Harmony=" + harmony.Id);
				audioManagerGO = new GameObject("TE3AudioManager");
				Object.DontDestroyOnLoad(audioManagerGO);
				audioManagerGO.AddComponent<TE3AudioManager>();
				// Согласование съёмных рукояток с режимом хоста: настройки
				// приходят по сети позже спавна вагонов, поэтому проверка
				// идёт по таймеру, а не один раз.
				audioManagerGO.AddComponent<Te3HandlePresence>();
				audioManagerGO.AddComponent<Te3TractionDiagnostics>();
				UtilitiesModTrainPushFix.Connect();
				// АЛСН: лампы на пульте плюс подключение отдельной dll
				// с провайдером сигналов DVSignals.
				AlsnBridge.Connect(modEntry);
				// Мультиплеер: отдельная dll с сетевым слоем ТЭ-3
				// (синхронизация съёмных рукояток и прочей специфики).
				MultiplayerBridge.Connect(modEntry);
				modEntry.OnGUI = OnGui;
				modEntry.OnSaveGUI = OnSaveGui;
				modEntry.OnUnload = Unload;
			}
			catch (Exception ex)
			{
				mod.Logger.Log("[TE3] [Ошибка] Не удалось загрузить мод: " + ex);
				TE3Log.Write("MAIN", "ОШИБКА загрузки: " + ex);
				BootLog("ОШИБКА загрузки: " + ex.GetType().Name + ": " + ex.Message);
				return false;
			}
			BootLog("Load завершён успешно");
			return true;
		}

		// Прямой маркер в Player.log в обход всех логгеров: если мод молчит
		// и в файле, и в UMM-логгере — эти строки покажут, дошёл ли код.
		public static void BootLog(string message)
		{
			try
			{
				Debug.Log("[TE3-BOOT] " + message);
			}
			catch (Exception)
			{
			}
		}

		private static int settingsTab;

		private static void OnGui(UnityModManager.ModEntry modEntry)
		{
			if (Settings == null)
			{
				return;
			}
			Settings.Clamp();
			TE3Log.Verbose = Settings.VerboseLog;
		settingsTab = GUILayout.Toolbar(settingsTab,
			new[] { "Основное / Main", "Дым / Smoke", "ЭПК / EPK" },
			Array.Empty<GUILayoutOption>());
		if (settingsTab == 1)
		{
			OnGuiSmoke();
			return;
		}
		if (settingsTab == 2)
		{
			OnGuiEpk();
			return;
		}
		OnGuiMain();
		}

		private static void OnGuiMain()
		{
			TE3ModSettings Settings = Main.Settings;
			GUILayout.Label("Кран 395 (ТЭ-3) / Valve 395 (TE-3)", Array.Empty<GUILayoutOption>());
			Settings.ValveEnabled = GUILayout.Toggle(Settings.ValveEnabled, "Кран 395 включён (своя пневматика) / Valve 395 enabled (own pneumatics)", Array.Empty<GUILayoutOption>());
			Settings.ValveSoundsEnabled = GUILayout.Toggle(Settings.ValveSoundsEnabled, "Звуки крана / Valve sounds", Array.Empty<GUILayoutOption>());
			Settings.VerboseLog = GUILayout.Toggle(Settings.VerboseLog, "Подробный лог (TE3_debug.log) / Verbose log", Array.Empty<GUILayoutOption>());
			Settings.OwnTraction = GUILayout.Toggle(Settings.OwnTraction,
				"Своя тяга ТЭ-3 (выключено — тягой управляет игра) / Own traction",
				Array.Empty<GUILayoutOption>());
			Settings.SpeedLimitEnabled = GUILayout.Toggle(Settings.SpeedLimitEnabled,
				"Лимит скорости по паспорту (100 км/ч) / Passport speed limit",
				Array.Empty<GUILayoutOption>());
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label("Лимит, км/ч / Limit kmh:", GUILayout.Width(220f));
			Settings.SpeedLimitKmh = GUILayout.HorizontalSlider(Settings.SpeedLimitKmh, 30f, 300f, GUILayout.Width(160f));
			GUILayout.Label(Settings.SpeedLimitKmh.ToString("F1"), GUILayout.Width(40f));
			GUILayout.EndHorizontal();
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label("Начало торможения, км/ч / Ramp start:", GUILayout.Width(220f));
			Settings.SpeedLimitStartKmh = Mathf.Min(Settings.SpeedLimitStartKmh, Settings.SpeedLimitKmh);
			Settings.SpeedLimitStartKmh = GUILayout.HorizontalSlider(Settings.SpeedLimitStartKmh, 30f, Settings.SpeedLimitKmh, GUILayout.Width(160f));
			GUILayout.Label(Settings.SpeedLimitStartKmh.ToString("F1"), GUILayout.Width(40f));
			GUILayout.EndHorizontal();
			Settings.RemovableReverserHandle = GUILayout.Toggle(Settings.RemovableReverserHandle,
				"Съёмная рукоятка реверсора / Removable reverser handle",
				Array.Empty<GUILayoutOption>());
			Settings.RemovableBrakeHandle = GUILayout.Toggle(Settings.RemovableBrakeHandle,
				"Съёмная рукоятка отсечки / Removable brake cutout handle",
				Array.Empty<GUILayoutOption>());
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label("Реверсор:", GUILayout.Width(80f));
			Settings.HandleInteractKey = GUILayout.Toolbar(
				Mathf.Clamp(Settings.HandleInteractKey, 0, 6),
				new[] { "F10", "E", "F", "R", "Q", "G" },
				Array.Empty<GUILayoutOption>());
			GUILayout.EndHorizontal();
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label("Инвентарь:", GUILayout.Width(80f));
			Settings.HandleStowKey = GUILayout.Toolbar(
				Mathf.Clamp(Settings.HandleStowKey, 0, 6),
				new[] { "F9", "H", "B", "I", "O", "K" },
				Array.Empty<GUILayoutOption>());
			GUILayout.EndHorizontal();
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label("Отсечка:", GUILayout.Width(80f));
			Settings.BrakeHandleInteractKey = GUILayout.Toolbar(
				Mathf.Clamp(Settings.BrakeHandleInteractKey, 0, 6),
				new[] { "F7", "E", "F", "R", "Q", "G" },
				Array.Empty<GUILayoutOption>());
			GUILayout.EndHorizontal();
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label("Инвентарь:", GUILayout.Width(80f));
			Settings.BrakeHandleStowKey = GUILayout.Toolbar(
				Mathf.Clamp(Settings.BrakeHandleStowKey, 0, 6),
				new[] { "F8", "H", "B", "I", "O", "K" },
				Array.Empty<GUILayoutOption>());
			GUILayout.EndHorizontal();
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label("Громкость звуков крана:", GUILayout.Width(220f));
			Settings.SoundVolume = GUILayout.HorizontalSlider(Settings.SoundVolume, 0f, 3f, GUILayout.Width(160f));
			GUILayout.Label(Settings.SoundVolume.ToString("F2"), GUILayout.Width(40f));
			GUILayout.EndHorizontal();
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label("Давление в ТЦ, кгс/см² / Cylinder pressure:", GUILayout.Width(220f));
			Settings.MaxCylinderPressure = GUILayout.HorizontalSlider(Settings.MaxCylinderPressure, 1f, 6f, GUILayout.Width(160f));
			GUILayout.Label(Settings.MaxCylinderPressure.ToString("F1"), GUILayout.Width(40f));
			GUILayout.EndHorizontal();
		}

		// Отдельная вкладка дыма: все ползунки — те же, что у М62.
		private static void OnGuiSmoke()
		{
			TE3ModSettings Settings = Main.Settings;
			GUILayout.Label("Выхлоп 2Д100 / Exhaust 2D100", Array.Empty<GUILayoutOption>());
			Settings.ExhaustEffectsEnabled = GUILayout.Toggle(Settings.ExhaustEffectsEnabled,
				"Густой реалистичный дым + шиммер / Dense realistic smoke + shimmer",
				Array.Empty<GUILayoutOption>());
			if (!Settings.ExhaustEffectsEnabled)
			{
				return;
			}
			SmokeSlider(Settings, "Плотность чёрного дыма / Black smoke density:",
				Settings.ExhaustSootScale, 0.01f, 0.3f, (float v) => Settings.ExhaustSootScale = v);
			SmokeSlider(Settings, "Ширина дыма / Smoke width:",
				Settings.ExhaustSmokeWidth, 0.01f, 0.3f, (float v) => Settings.ExhaustSmokeWidth = v);
			SmokeSlider(Settings, "Густота дыма (частиц) / Smoke density (particles):",
				Settings.ExhaustSmokeDensity, 0.01f, 0.3f, (float v) => Settings.ExhaustSmokeDensity = v);
			SmokeSlider(Settings, "Клубы при наборе позиций / Puffs on notch build-up:",
				Settings.ExhaustSmokeKick, 0.01f, 0.3f, (float v) => Settings.ExhaustSmokeKick = v);
			SmokeSlider(Settings, "Длительность дыма (выше/дольше) / Smoke duration (higher/longer):",
				Settings.ExhaustSmokeDuration, 0.01f, 0.3f, (float v) => Settings.ExhaustSmokeDuration = v);
			SmokeSlider(Settings, "Тяжесть дыма (стелется, не вверх) / Smoke heaviness (spreads, not up):",
				Settings.ExhaustSmokeHeaviness, 0.01f, 0.3f, (float v) => Settings.ExhaustSmokeHeaviness = v);
			SmokeSlider(Settings, "Интенсивность шиммера / Shimmer strength:",
				Settings.ExhaustShimmerStrength, 0.01f, 0.3f, (float v) => Settings.ExhaustShimmerStrength = v);
		}

		private static void SmokeSlider(TE3ModSettings settings, string label, float value, float min, float max, Action<float> set)
		{
			GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
			GUILayout.Label(label, GUILayout.Width(200f));
			set(GUILayout.HorizontalSlider(value, min, max, GUILayout.Width(160f)));
			GUILayout.Label(value.ToString("F2"), GUILayout.Width(40f));
			GUILayout.EndHorizontal();
		}

		// Отдельная вкладка ЭПК: те же настройки, что в старом моде М62.
	private static void OnGuiEpk()
	{
		TE3ModSettings Settings = Main.Settings;
		GUILayout.Label("ЭПК / бдительность (EPK / vigilance)", Array.Empty<GUILayoutOption>());
		GUILayout.Label("Порты: kluchEPK — ключ, RB1 — кнопка РБ, kranEPK — кран пневматики.",
			Array.Empty<GUILayoutOption>());
		bool epkReal = Settings.EpkMode == EpkLogicMode.Realistic;
		Settings.EpkMode = GUILayout.Toggle(epkReal,
			"Реальная логика ЭПК (ПТЭ РЖД, как на М62) / Realistic EPK logic (RZD PTE, like on the M62)",
			Array.Empty<GUILayoutOption>()) ? EpkLogicMode.Realistic : EpkLogicMode.Simplified;
		if (Settings.EpkMode == EpkLogicMode.Realistic)
		{
			EpkIntSlider(Settings, "Период по зелёному/жёлтому, с / Period on green/yellow, s:",
				Settings.EpkPeriodGreenYellow, 20, 120, (int v) => Settings.EpkPeriodGreenYellow = v);
			EpkIntSlider(Settings, "Период по белому (маневровый), с / Period on white (shunting), s:",
				Settings.EpkPeriodWhite, 20, 120, (int v) => Settings.EpkPeriodWhite = v);
			EpkIntSlider(Settings, "Окно подтверждения РБ, с / RB confirm window, s:",
				Settings.EpkConfirmWindow, 4, 12, (int v) => Settings.EpkConfirmWindow = v);
			EpkIntSlider(Settings, "Анти-зажим РБ, с / RB anti-hold max, s:",
				Settings.EpkRbHoldMax, 5, 120, (int v) => Settings.EpkRbHoldMax = v);
			Settings.EpkAntiHold = GUILayout.Toggle(Settings.EpkAntiHold,
				"Анти-зажим РБ (удержание не подтверждает) / RB anti-hold (holding does not confirm)",
				Array.Empty<GUILayoutOption>());
			Settings.EpkDisableOnCoast = GUILayout.Toggle(Settings.EpkDisableOnCoast,
				"Не проверять периодически на выбеге / No periodic checks while coasting",
				Array.Empty<GUILayoutOption>());
			Settings.EpkSpeedSanction = GUILayout.Toggle(Settings.EpkSpeedSanction,
				"Санкция скорости после срыва (резать тягу) / Speed sanction after trip (cut traction)",
				Array.Empty<GUILayoutOption>());
			if (Settings.EpkSpeedSanction)
			{
				EpkIntSlider(Settings, "Предел санкции, км/ч / Sanction speed limit, km/h:",
					Settings.EpkSanctionLimit, 5, 50, (int v) => Settings.EpkSanctionLimit = v);
			}
			Settings.EpkShuntingDefault = GUILayout.Toggle(Settings.EpkShuntingDefault,
				"Режим по умолчанию: маневровый (иначе поездной) / Default mode: shunting (otherwise train)",
				Array.Empty<GUILayoutOption>());
		}
	}

	private static void EpkIntSlider(TE3ModSettings settings, string label, int value, int min, int max, Action<int> set)
	{
		GUILayout.BeginHorizontal(Array.Empty<GUILayoutOption>());
		GUILayout.Label(label, GUILayout.Width(210f));
		set(Mathf.RoundToInt(GUILayout.HorizontalSlider((float)value, (float)min, (float)max, GUILayout.Width(160f))));
		GUILayout.Label(value.ToString(), GUILayout.Width(40f));
		GUILayout.EndHorizontal();
	}

	private static void OnSaveGui(UnityModManager.ModEntry modEntry)
		{
			if (Settings != null)
			{
				Settings.Save(modEntry);
				TE3Log.Write("MAIN", "Настройки сохранены: звук=" + Settings.SoundVolume
					+ " ТЦ=" + Settings.MaxCylinderPressure);
			}
		}

		private static bool Unload(UnityModManager.ModEntry modEntry)
		{
			try
			{
				if (harmony != null)
				{
					harmony.UnpatchAll(modEntry.Info.Id);
					harmony = null;
				}
				if (audioManagerGO != null)
				{
					Object.Destroy(audioManagerGO);
					audioManagerGO = null;
				}
				AlsnBridge.Unload();
				MultiplayerBridge.Unload();
				UtilitiesModTrainPushFix.Unpatch();
				TE3BrakeWave.Shutdown();
				Te3Sections.Shutdown();
				DetachableHandle.ClearParkedVrHandles();
				Settings = null;
				TE3Log.Write("MAIN", "Мод выгружен.");
				TE3Log.Flush();
				mod = null;
			}
			catch (Exception ex)
			{
				Log("[TE3] [Ошибка] Не удалось выгрузить мод: " + ex);
			}
			return true;
		}
	}
}
