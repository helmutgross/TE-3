using System;
using UnityModManagerNet;

namespace TE3Logic
{
	[Serializable]
	public class TE3ModSettings : UnityModManager.ModSettings, IEquatable<TE3ModSettings>
	{
		public bool ValveEnabled = true;
		public bool ValveSoundsEnabled = true;

		// Громкость звуков крана. 1 — как на М62-130, можно поднять до 3.
		public float SoundVolume = 1f;

		// Подробный лог (пишет TE3_debug.log в папку мода). По умолчанию
		// ВЫКЛЮЧЕН: при verbose каждая строка мода дублируется ещё и в
		// консоль Unity/UMM, а на двухсекционном локомотиве поток
		// удваивается — настоящие ошибки в нём не видно. Включать только
		// на время диагностики.
		public bool VerboseLog = false;

		// Своя тяга ТЭ-3: момент на колёсах считает паспортная модель и
		// штатная цепь секции перекрыта. Выключено: тягой управляет игра,
		// модель молчит, ступени поля и соединение ТЭД остаются ванильными.
		//
		// Дефолт ВЫКЛЮЧЕН, ровно как в рабочей сборке мода (сверено с
		// E:\TE-3\TE3Logic.dll): тягой ведёт штатная цепь секции, тумблер в GUI
		// по умолчанию выключен. Включать без сверки в игре не стоит — на этом
		// префабе паспортная модель дала РОВНО ПОЛОВИНУ мощности штатной цепи
		// (04.12.2026: тяга вдвое меньше номинальной, лампа сброса нагрузки не
		// гаснет). Приборы и лампы это не ломает: их код читает генератор и его
		// мощность и при выключенной своей тяге.
		public bool OwnTraction;

		// Ограничение скорости по паспорту. Конструкционная скорость ТЭ-3 —
		// 100 км/ч, штатная цепь игры сама по себе выше не ограничивает
		// (в логе тепловоз разгонялся до 139 км/ч при оборотах ТЭД 2794,
		// выше maxMotorRpm=2200). Лимитер пишет тормозной момент в
		// tm.TORQUE_OUT поверх штатного, пока скорость выше предела.
		public bool SpeedLimitEnabled = true;
		public float SpeedLimitKmh = 100f;

		// Мягкий упор: от этой скорости лимитер начинает плавно притормаживать
		// и к SpeedLimitKmh достигает полного усилия SpeedLimitHoldForceN.
		// Основной разгон — по противо-ЭДС (паспортная цепь): уверенно до 85,
		// дальше спокойнее до конструкционной 100. Дефолт 97: лимитер не
		// трогает разгон и работает только как потолок у самой вершины.
		public float SpeedLimitStartKmh = 97f;
		public float SpeedLimitHoldForceN = 90000f;

		// Доля давления в тормозных цилиндрах от полного (кгс/см²).
		public float MaxCylinderPressure = 4f;

		// Съёмная рукоятка реверсора: появляется в руках при загрузке кабины,
		// ставится в гнездо и открывает реверсер. Выключено.
		public bool RemovableReverserHandle = false;

		// Съёмная рукоятка отсечки тормоза: то же самое для kran367.
		public bool RemovableBrakeHandle = false;

		// Клавиша взять/вставить рукоятку реверсора — индекс в списке
		// F10, E, F, R, Q, G, X.
		public int HandleInteractKey = 0;

		// Клавиша «убрать в инвентарь / взять из инвентаря» для рукоятки
		// реверсора — индекс в списке F9, H, B, I, O, K, N.
		public int HandleStowKey = 0;

		// Клавиша взять/вставить рукоятку отсечки — индекс в списке
		// F7, E, F, R, Q, G, X.
		public int BrakeHandleInteractKey = 0;

		// Клавиша «убрать в инвентарь / взять из инвентаря» для рукоятки
		// отсечки — индекс в списке F8, H, B, I, O, K, N.
		public int BrakeHandleStowKey = 0;

		// Выхлоп 2Д100: густой дым + шиммер, принцип и калибровка — как
		// у М62 (все ползунки ниже — те же самые, 0,01..0,3).
		public bool ExhaustEffectsEnabled = true;
		// Плотность чёрного дыма (сажа).
		public float ExhaustSootScale = 0.09f;
		// Ширина дымового столба.
		public float ExhaustSmokeWidth = 0.11f;
		// Густота (число частиц).
		public float ExhaustSmokeDensity = 0.06f;
		// Клубы при наборе позиций (турбояма).
		public float ExhaustSmokeKick = 0.18f;
		// Длительность жизни частиц (выше/дольше).
		public float ExhaustSmokeDuration = 0.09f;
		// Тяжесть дыма (стелется, а не вверх).
		public float ExhaustSmokeHeaviness = 0.13f;
		// Интенсивность марева (шиммер).
		public float ExhaustShimmerStrength = 0.03f;

		// ЭПК / бдительность — те же настройки, что в старом моде М62.
		// Ключ kluchEPK включает ЭПК (короткий свисток + лампы АЛСН),
		// кнопка RB1 подтверждает свистки, кран kranEPK открывает
		// пневматику: закрытый кран на ходу или к началу езды — срыв.
		public EpkLogicMode EpkMode = EpkLogicMode.Realistic;
		public int EpkPeriodGreenYellow = 75;
		public int EpkPeriodWhite = 75;
		public int EpkConfirmWindow = 7;
		public int EpkRbHoldMax = 30;
		public bool EpkAntiHold = true;
		public bool EpkDisableOnCoast = true;
		public bool EpkSpeedSanction = true;
		public int EpkSanctionLimit = 20;
		public bool EpkShuntingDefault = false;

		public void Clamp()
		{
			MaxCylinderPressure = ClampValue(MaxCylinderPressure, 1f, 6f);
			SoundVolume = ClampValue(SoundVolume, 0f, 3f);
			SpeedLimitKmh = ClampValue(SpeedLimitKmh, 30f, 300f);
			SpeedLimitStartKmh = ClampValue(SpeedLimitStartKmh, 0f, SpeedLimitKmh);
			SpeedLimitHoldForceN = ClampValue(SpeedLimitHoldForceN, 1000f, 300000f);
			ExhaustSootScale = ClampValue(ExhaustSootScale, 0.01f, 0.3f);
			ExhaustSmokeWidth = ClampValue(ExhaustSmokeWidth, 0.01f, 0.3f);
			ExhaustSmokeDensity = ClampValue(ExhaustSmokeDensity, 0.01f, 0.3f);
			ExhaustSmokeKick = ClampValue(ExhaustSmokeKick, 0.01f, 0.3f);
			ExhaustSmokeDuration = ClampValue(ExhaustSmokeDuration, 0.01f, 0.3f);
			ExhaustSmokeHeaviness = ClampValue(ExhaustSmokeHeaviness, 0.01f, 0.3f);
			ExhaustShimmerStrength = ClampValue(ExhaustShimmerStrength, 0.01f, 0.3f);
			EpkPeriodGreenYellow = ClampInt(EpkPeriodGreenYellow, 20, 120);
			EpkPeriodWhite = ClampInt(EpkPeriodWhite, 20, 120);
			EpkConfirmWindow = ClampInt(EpkConfirmWindow, 4, 12);
			EpkRbHoldMax = ClampInt(EpkRbHoldMax, 5, 120);
			EpkSanctionLimit = ClampInt(EpkSanctionLimit, 5, 50);
		}

		private static float ClampValue(float value, float min, float max)
		{
			if (float.IsNaN(value))
			{
				return min;
			}
			if (value < min)
			{
				return min;
			}
			if (value > max)
			{
				return max;
			}
			return value;
		}

		private static int ClampInt(int value, int min, int max)
		{
			if (value < min)
			{
				return min;
			}
			if (value > max)
			{
				return max;
			}
			return value;
		}

		public new void Save(UnityModManager.ModEntry modEntry)
		{
			Clamp();
			UnityModManager.ModSettings.Save(this, modEntry);
		}

		public bool Equals(TE3ModSettings other)
		{
			if (other == null)
			{
				return false;
			}
			return ValveEnabled == other.ValveEnabled
				&& ValveSoundsEnabled == other.ValveSoundsEnabled
				&& SoundVolume.Equals(other.SoundVolume)
				&& VerboseLog == other.VerboseLog
				&& OwnTraction == other.OwnTraction
				&& SpeedLimitEnabled == other.SpeedLimitEnabled
				&& SpeedLimitKmh.Equals(other.SpeedLimitKmh)
				&& SpeedLimitStartKmh.Equals(other.SpeedLimitStartKmh)
				&& SpeedLimitHoldForceN.Equals(other.SpeedLimitHoldForceN)
				&& MaxCylinderPressure.Equals(other.MaxCylinderPressure)
				&& RemovableReverserHandle == other.RemovableReverserHandle
				&& RemovableBrakeHandle == other.RemovableBrakeHandle
				&& HandleInteractKey == other.HandleInteractKey
				&& HandleStowKey == other.HandleStowKey
				&& BrakeHandleInteractKey == other.BrakeHandleInteractKey
				&& BrakeHandleStowKey == other.BrakeHandleStowKey
				&& ExhaustEffectsEnabled == other.ExhaustEffectsEnabled
				&& ExhaustSootScale.Equals(other.ExhaustSootScale)
				&& ExhaustSmokeWidth.Equals(other.ExhaustSmokeWidth)
				&& ExhaustSmokeDensity.Equals(other.ExhaustSmokeDensity)
				&& ExhaustSmokeKick.Equals(other.ExhaustSmokeKick)
				&& ExhaustSmokeDuration.Equals(other.ExhaustSmokeDuration)
				&& ExhaustSmokeHeaviness.Equals(other.ExhaustSmokeHeaviness)
				&& ExhaustShimmerStrength.Equals(other.ExhaustShimmerStrength)
				&& EpkMode == other.EpkMode
				&& EpkPeriodGreenYellow == other.EpkPeriodGreenYellow
				&& EpkPeriodWhite == other.EpkPeriodWhite
				&& EpkConfirmWindow == other.EpkConfirmWindow
				&& EpkRbHoldMax == other.EpkRbHoldMax
				&& EpkAntiHold == other.EpkAntiHold
				&& EpkDisableOnCoast == other.EpkDisableOnCoast
				&& EpkSpeedSanction == other.EpkSpeedSanction
				&& EpkSanctionLimit == other.EpkSanctionLimit
				&& EpkShuntingDefault == other.EpkShuntingDefault;
		}
	}
}
