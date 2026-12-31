using UnityEngine;

namespace TE3Logic
{
	// Общие константы и настройки, разделяемые между несколькими компонентами.
	// Вынесены сюда, чтобы избежать дублирования «магических чисел» и
	// иметь одно место для калибровки.
	public static class Te3Constants
	{
		// ---- Ограничитель скорости (ТЭ-3, конструкционные 100 км/ч) ----
		// Порог активации лимитера (силы торможения, Н). Ниже — считаем
		// лимитер неактивным.
		public const float MaxActiveForceN = 500f;

		// ---- ALSN ----
		// Дистанция, при которой красный огонь применяется немедленно,
		// без задержки фильтра (м).
		public const float RedForcedDistanceM = 100f;
		// Задержка смены огня (кроме красного), с.
		public const float LampSwitchDelayS = 0.4f;

		// ---- ЭПК ----
		public const float EmergencyDelaySec = 7f;
		public const float ShortWhistleSec = 1f;
		public const float PeriodicIntervalSec = 120f;
		public const float StandstillSpeedKmh = 5f;
		public const float StandstillBrakePressure = 1f;

		// ---- Тяга ----
		// Константа kФ (В·с/рад) из номинала 275 В @ 550 об/мин ЭДТ-200А.
		public const float MotorFluxConstant = 4.7745f;
		// Потолок напряжения генератора (В).
		public const float GeneratorMaxVoltageV = 820f;
		// Номинальный ток ТЭД (А).
		public const float MotorRatedCurrentA = 815f;
		// Передаточное отношение редуктора.
		public const float GearRatio = 4.4118f;
		// Радиус колеса (м).
		public const float WheelRadiusM = 0.525f;

		// ---- Отказы ----
		// Порог износа контактов: при 0.8 — риск незамыкания.
		public const float ContactorWearThreshold = 0.8f;
		// Порог износа щёток: при 0.9 — резкое снижение тока.
		public const float BrushWearThreshold = 0.9f;
		// Множитель силы при слабой ветви.
		public const float WeakBranchFactor = 0.5f;

		// ---- Дым / шиммер ----
		public const float ExhaustRatedPowerW = 1472f * 1000f;
		public const int ExhaustNotchCount = 16;

		// ---- Компрессор ----
		public const float MinPressureForReverserBar = 4.5f;
		public const float PressureDropPerSecWhenFailed = 0.3f;

		// Утилита: линейная интерполяция между min и max по нормализованному
		// значению t (0..1), с жёстким clamping.
		public static float Map(float t, float min, float max)
		{
			return Mathf.Lerp(min, max, Mathf.Clamp01(t));
		}
	}
}
