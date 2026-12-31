using System.Runtime.CompilerServices;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TE3Logic
{
	// Тепловой и смазочный режим дизеля 2Д100 одной секции ТЭ-3.
	public class DieselThermalModel
	{
		internal const float WaterTripC = 90f; // ТРК-3, 2Д100.
		internal const float OilTripC = 75f;   // Эксплуатационный предел 2Д100.
		internal const float WaterResetC = 82f;
		internal const float OilResetC = 68f;

		public float AmbientC = 15f;
		public float WaterWarmThresholdC = 45f;
		private const float WaterMaxC = 110f;
		private const float OilMaxC = 105f;
		private const float WaterPassiveLoss = 0.0014f;
		private const float OilPassiveLoss = 0.00115f;
		private const float WaterOilExchange = 0.0003f;

		public bool LoadCutout { get; private set; }

		// Давления, бары
		// ------------------------------------------------------------------

		// Давление масла линейно по оборотам дизеля (2Д100): холостые —
		// 3,0 кгс/см2, номинальные обороты — 5,5 кгс/см2.
		public float OilPressureIdleBar = 3.0f;  // холостые
		public float OilPressureFullBar = 5.5f;  // номинальные обороты
		public float OilPressureMinBar = 1.5f;   // реле давления масла
		public float OilPressureRiseTau = 1.5f;
		public float OilPressureFallTau = 1.0f;

		public float FuelPressureIdleBar = 2.0f; // норма 1,8-2,5
		public float FuelPressureFullBar = 2.4f;
		public float FuelPressureRiseTau = 2.0f;
		public float FuelPressureFallTau = 1.2f;
		// Нижняя граница нормы: ниже неё система считается незалитой и пуск
		// дизеля запрещён. Стартовать с пустым баком бессмысленно — дизель
		// не заведётся или заглохнет на ходу.
		public float FuelPressureReadyBar = 1.8f;

		// Дребезг стрелки манометра масла. На реальном 2Д100 иглу трясёт
		// пульсация давления от масляного насоса, и трясёт В ТАКТ С ОБОРОТАМИ:
		// на холостых — редкое мелкое подрагивание, на номинале — быстрая
		// заметная дрожь. Поэтому и частота, и размах растут с оборотами.
		public float OilJitterBar = 0.15f;        // размах на номинальных оборотах
		public float OilJitterIdleFactor = 0.5f;  // доля размаха на холостых
		public float OilJitterIdleHz = 4.5f;      // частота пульсации на холостых
		public float OilJitterFullHz = 13f;       // частота на номинальных оборотах

		// Показания двух секций не совпадают: у каждой свой насос и своя
		// магистраль. Расхождение медленно «дышит», разница периодически
		// доходит до OilSectionDeltaBar (0,5-1 атм). Знаки у секций разные,
		// поэтому в среднем показание остаётся номинальным (3,0 / 5,5).
		public float OilSectionDeltaBar = 1.0f;   // максимальная разница секций
		public float OilSectionMinPeriod = 20f;   // с; нижний период гуляния
		public float OilSectionMaxPeriod = 38f;   // с; верхний период гуляния

		public float FuelJitterBar = 0.04f;

		// Воздух пневмоконтакторов, реверсоров, свистка и тифона берётся из
		// питательной магистрали (ПМ) через редуктор. ПМ — это регулируемый
		// резервуар: компрессор держит его в диапазоне 7,5-8,5 бар, поэтому
		// редуктор насыщен и на выходе стабильно держит уставку 5,0 бар.
		// Показание не зависит от дизеля: воздух в сети есть и при заглушенном
		// дизеле, просто компрессор не подкачивает.
		//
		// Редуктор понижает давление (РЕД1/РЕД2 № 348 на 2ТЭ10М: 9,0 -> 5,0
		// бар), а не держит его в узкой полосе: пока давления в ПМ хватает,
		// на выходе уставка, а при просадке ПМ ниже уставки за выходом следует
		// за ним. Отсюда min(уставка, давление в ПМ).
		public float ContactorAirBar = 5.0f;     // уставка редуктора
		public float ContactorAirRiseTau = 8f;
		public float ContactorAirFallTau = 4f;

		// ------------------------------------------------------------------
		// Текущее состояние
		// ------------------------------------------------------------------

		private float waterC;
		private float oilC;
		private float oilPressureBar;
		private float fuelPressureBar;
		private float contactorAirBar;
		private float supplyAirBar;
		private bool primed;
		private bool restored;
		// Состояние насоса нужно помнить для лога: сам порт после записи
		// выключателем может в любой кадр переписаться.
		private bool fuelPumpOnState;
		private float oilJitter;
		private float oilJitterPhase;
		private float oilJitterPhase2;
		private float oilJitterPhase3;
		// У каждой секции свой масляный насос, поэтому своя частота пульсации:
		// без этого обе иглы трясло бы в один ритм (обороты-то общие) и они
		// выглядели бы синхронными.
		private float oilJitterFreqScale;
		private float oilSectionBias;
		private float oilSectionPhase;
		private float oilSectionOmega;
		private float fuelJitter;

		public float WaterTempC
		{
			get { return waterC; }
		}

		public float OilTempC
		{
			get { return oilC; }
		}

		public float OilPressureBar
		{
			get { return oilPressureBar; }
		}

		public float FuelPressureBar
		{
			get { return fuelPressureBar; }
		}

		public float ContactorAirBarNow
		{
			get { return contactorAirBar; }
		}

		// Показание масла: базовое давление плюс медленное расхождение секций
		// и быстрый дребезг насоса — то, что идёт в порт прибора. Отклонения
		// живут только при реальном давлении: у заглушённого дизеля игла
		// стоит мёртво в нуле, а не дрожит вокруг него.
		public float OilPressureShownBar
		{
			get
			{
				if (oilPressureBar <= 0.2f)
				{
					return 0f;
				}
				return Mathf.Max(0f, oilPressureBar + oilSectionBias + oilJitter);
			}
		}

		public float FuelPressureShownBar
		{
			get
			{
				float jitter = fuelPressureBar > 0.2f ? fuelJitter : 0f;
				return Mathf.Max(0f, fuelPressureBar + jitter);
			}
		}

		// Система залита: рабочее давление топлива достигнуто. До этого пуск
		// дизеля запрещён, иначе он не заведётся.
		public bool FuelPressureReady
		{
			get { return fuelPressureBar >= FuelPressureReadyBar; }
		}

		// Давление в питательной магистрали, бар. Держится в диапазоне
		// 7,5-8,5 бар, пока компрессор работает.
		public float SupplyAirBar
		{
			get { return supplyAirBar; }
		}

		// Следить ли за прогревом. Пока дизель холодный и под нагрузкой, тяга
		// ограничена — машинист должен ждать +45 C, и приборы это показывают.
		public bool IsCold
		{
			get { return waterC < WaterWarmThresholdC || oilC < WaterWarmThresholdC; }
		}

		public bool IsWarmedUp
		{
			get { return !IsCold; }
		}

		public string Describe()
		{
			return "вода=" + waterC.ToString("F1") + "C"
				+ " масло=" + oilC.ToString("F1") + "C"
				+ " P_масла=" + oilPressureBar.ToString("F2") + "бар"
				+ " P_топл=" + fuelPressureBar.ToString("F2") + "бар"
				+ (FuelPressureReady ? "" : "(не залито)")
				+ " P_конт=" + contactorAirBar.ToString("F2") + "бар"
				+ " (ПМ=" + supplyAirBar.ToString("F2") + ")"
				+ (fuelPumpOnState ? " насос=ВКЛ" : " насос=ВЫКЛ")
				+ " " + (IsCold ? "ХОЛОДНЫЙ" : "прогрет");
		}

		// ------------------------------------------------------------------
		// Обновление
		// ------------------------------------------------------------------

		public void Update(float dt, bool engineOn, float loadFraction, float rpmFraction,
			float supplyAirBar, bool fuelPumpOn, float airOpening, float fanSpeed, float speedKmh)
		{
			if (dt <= 0f)
			{
				return;
			}
			loadFraction = Mathf.Clamp01(loadFraction);
			rpmFraction = Mathf.Clamp01(rpmFraction);
			fuelPumpOnState = fuelPumpOn;
			// this. обязателен: параметр называется так же, как поле, и без
			// него присваивание уходит в параметр, а поле остаётся нулём.
			this.supplyAirBar = Mathf.Max(0f, supplyAirBar);
			if (!primed)
			{
				if (!restored)
				{
					waterC = AmbientC;
					oilC = AmbientC;
				}
				oilPressureBar = 0f;
				fuelPressureBar = 0f;
				contactorAirBar = Mathf.Min(ContactorAirBar, supplyAirBar);
				// У каждой секции свой масляный насос: расхождение показаний
				// заводим со случайной фазы и слегка разной частоты, чтобы
				// разница двух секций медленно «дышала», а не стояла постоянной.
				oilSectionPhase = Random.value * (2f * Mathf.PI);
				oilSectionOmega = 2f * Mathf.PI
					/ Random.Range(OilSectionMinPeriod, OilSectionMaxPeriod);
				// Фазу и частоту дрожания тоже разводим по секциям: иначе оба
				// манометра тряслись бы синхронно (обороты двигателя-то общие),
				// чего у двух независимых насосов не бывает.
				oilJitterPhase = Random.value * (2f * Mathf.PI);
				oilJitterPhase2 = Random.value * (2f * Mathf.PI);
				oilJitterPhase3 = Random.value * (2f * Mathf.PI);
				oilJitterFreqScale = Random.Range(0.78f, 1.24f);
				primed = true;
			}

			// Приток тепла зависит от фактической нагрузки и оборотов.
			// Один воздушный тракт охлаждает оба ряда радиаторов. Вода
			// и масло обмениваются теплом через детали дизеля.
			float ramAir = Mathf.Lerp(0.25f, 1f, Mathf.Clamp01(speedKmh / 80f));
			float airflow = Mathf.Clamp01(airOpening) * (0.0007f * ramAir
				+ (engineOn ? 0.0058f * fanSpeed * Mathf.Lerp(0.62f, 1f, rpmFraction) : 0f));
			float waterHeat = engineOn ? 0.09f + 0.30f * loadFraction + 0.05f * rpmFraction : 0f;
			float oilHeat = engineOn ? 0.06f + 0.225f * loadFraction + 0.035f * rpmFraction : 0f;
			float exchange = (waterC - oilC) * WaterOilExchange;
			waterC = HeatBalance(waterC, waterHeat - exchange, WaterPassiveLoss + airflow, dt);
			oilC = HeatBalance(oilC, oilHeat + exchange, OilPassiveLoss + airflow * 0.94f, dt);
			LoadCutout = LoadCutout
				? waterC > WaterResetC || oilC > OilResetC
				: waterC >= WaterTripC || oilC >= OilTripC;

			float oilTargetBar = engineOn
				? Mathf.Max(Mathf.Lerp(OilPressureIdleBar, OilPressureFullBar, rpmFraction), OilPressureMinBar)
				: 0f;
			oilPressureBar = Approach(oilPressureBar, oilTargetBar,
				oilTargetBar > oilPressureBar ? OilPressureRiseTau : OilPressureFallTau, dt);

			// Давление топлива держит топливный насос, а не дизель. На настоящем
			// тепловозе перед пуском систему обязательно заливают: насос гоняет
			// топливо, давление поднимается до нормы, и только после этого
			// машинист жмёт пуск. Поэтому fuelPumpOn учитывается независимо от
			// того, запущен ли мотор.
			if (fuelPumpOn)
			{
				// На работающем дизеле давление идёт за оборотами (расход
				// больше), на стоящем — к нижней границе нормы.
				float fuelRpm = engineOn ? rpmFraction : 0f;
				float fuelTargetBar = Mathf.Lerp(FuelPressureIdleBar, FuelPressureFullBar, fuelRpm);
				fuelPressureBar = Approach(fuelPressureBar, fuelTargetBar,
					fuelTargetBar > fuelPressureBar ? FuelPressureRiseTau : FuelPressureFallTau, dt);
			}
			else
			{
				// Насос выключен — давление стравливается. Дизель при этом без
				// насоса всё равно не работает, но вибрать по манометру можно.
				fuelPressureBar = Approach(fuelPressureBar, 0f, FuelPressureFallTau, dt);
			}

			// Воздух контакторов не зависит от дизеля: редуктор держит уставку,
			// а если в питательной магистрали воздуха меньше уставки, манометр
			// показывает что дошло.
			float airTarget = Mathf.Min(ContactorAirBar, supplyAirBar);
			contactorAirBar = Approach(contactorAirBar, airTarget,
				airTarget > contactorAirBar ? ContactorAirRiseTau : ContactorAirFallTau, dt);

			waterC = Mathf.Clamp(waterC, AmbientC, WaterMaxC);
			oilC = Mathf.Clamp(oilC, AmbientC, OilMaxC);
			oilPressureBar = Mathf.Clamp(oilPressureBar, 0f, 6f);
			fuelPressureBar = Mathf.Clamp(fuelPressureBar, 0f, 4f);
			contactorAirBar = Mathf.Clamp(contactorAirBar, 0f, ContactorAirBar);

			oilJitter = OilPulsation(dt, engineOn ? rpmFraction : 0f);
			oilSectionPhase += dt * oilSectionOmega;
			if (oilSectionPhase > 1e6f)
			{
				oilSectionPhase -= 1e6f;
			}
			oilSectionBias = OilSectionDeltaBar * 0.5f * Mathf.Sin(oilSectionPhase);
			fuelJitter = Jitter(fuelJitter, FuelJitterBar, dt);
		}

		// Дребезг иглы манометра масла: пульсация давления от масляного
		// насоса. Частота и размах растут с оборотами — игла трясётся
		// «в такт» с дизелем. Но у каждой секции СВОЙ насос, поэтому базовая
		// частота умножена на случайный для секции множитель: две иглы в одной
		// кабине пульсируют вразнобой и периодически «расходятся-сходятся».
		// Наложены три несоизмеримые гармоники — выходит неровная, живая
		// пульсация, а не чистый синус.
		private float OilPulsation(float dt, float rpmFraction)
		{
			float twoPi = 2f * Mathf.PI;
			float hz = Mathf.Lerp(OilJitterIdleHz, OilJitterFullHz, rpmFraction)
				* oilJitterFreqScale;
			float amp = OilJitterBar * Mathf.Lerp(OilJitterIdleFactor, 1f, rpmFraction);
			oilJitterPhase = Wrap2Pi(oilJitterPhase + dt * hz * twoPi);
			oilJitterPhase2 = Wrap2Pi(oilJitterPhase2 + dt * hz * 2.17f * twoPi);
			oilJitterPhase3 = Wrap2Pi(oilJitterPhase3 + dt * hz * 3.61f * twoPi);
			float wave = 0.55f * Mathf.Sin(oilJitterPhase)
				+ 0.28f * Mathf.Sin(oilJitterPhase2 + 1.3f)
				+ 0.17f * Mathf.Sin(oilJitterPhase3 + 2.6f);
			return amp * wave;
		}

		// Приведение фазы к [0, 2π): без переполнения float при долгой работе
		// и без скачков синуса на каждом витке.
		private static float Wrap2Pi(float phase)
		{
			float twoPi = 2f * Mathf.PI;
			return phase - twoPi * Mathf.Floor(phase / twoPi);
		}

		// Низкочастотный шум: случайная цель + подтягивание к ней. Чистый
		// Random на каждом кадре при FixedUpdate 50 Гц дал бы не живую иглу,
		// а помехи, поэтому цель меняется медленно, а игла следует за ней.
		private static float Jitter(float current, float amplitude, float dt)
		{
			float target = (Random.value * 2f - 1f) * amplitude;
			return current + (target - current) * Mathf.Clamp01(dt * 3f);
		}

		private float HeatBalance(float current, float heat, float loss, float dt)
		{
			return Approach(current, AmbientC + heat / loss, 1f / loss, dt);
		}

		internal JObject WriteSave()
		{
			return primed || restored
				? new JObject { ["water"] = waterC, ["oil"] = oilC, ["cutout"] = LoadCutout }
				: null;
		}

		internal void ReadSave(JObject state)
		{
			float? water = (float?)state?["water"];
			float? oil = (float?)state?["oil"];
			if (!(water >= AmbientC && water <= WaterMaxC && oil >= AmbientC && oil <= OilMaxC))
				return;
			waterC = water.Value;
			oilC = oil.Value;
			LoadCutout = ((bool?)state["cutout"]).GetValueOrDefault();
			restored = true;
		}

		// Разгон к цели по экспоненте: работает при любом dt и никогда не
		// перескакивает цель, в отличие от MoveTowards с фиксированным шагом.
		private static float Approach(float current, float target, float tau, float dt)
		{
			if (tau <= 0.01f)
			{
				return target;
			}
			return current + (target - current) * (1f - Mathf.Exp(-dt / tau));
		}
	}

	internal static class Te3ThermalSave
	{
		private const string Key = "te3Thermal";
		private static readonly ConditionalWeakTable<TrainCar, JObject> pending =
			new ConditionalWeakTable<TrainCar, JObject>();

		internal static void Restore(TrainCar car, DieselThermalModel model)
		{
			if (pending.TryGetValue(car, out var saved))
			{
				model.ReadSave(saved);
				pending.Remove(car);
			}
		}

		[HarmonyPatch(typeof(CarsSaveManager), nameof(CarsSaveManager.RestoreCarState))]
		private static class LoadPatch
		{
			private static void Postfix(TrainCar spawnedCar, JObject modCarState)
			{
				if (!Te3Sections.IsTe3(spawnedCar) || !(modCarState?[Key] is JObject saved))
					return;
				pending.Remove(spawnedCar);
				pending.Add(spawnedCar, saved);
			}
		}

		[HarmonyPatch(typeof(CarsSaveManager), nameof(CarsSaveManager.GetCarSaveData))]
		private static class SavePatch
		{
			private static void Postfix(TrainCar car, JObject __result)
			{
				if (__result == null || !Te3Sections.IsTe3(car))
					return;
				JObject saved = Te3Sections.Behavior(car)?.ThermalSaveData();
				if (saved == null && !pending.TryGetValue(car, out saved))
					return;
				if (!(__result["modCarState"] is JObject modState))
				{
					modState = new JObject();
					__result["modCarState"] = modState;
				}
				modState[Key] = saved;
			}
		}
	}
}
