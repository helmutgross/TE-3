using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace TE3Logic
{
	// Собственная тяга ТЭ-3.
	//
	// Штатная цепь секции DV считает тягу от компонентов префаба, и два её
	// свойства не лечатся настройкой портов: момент мотор-комплекта идёт как
	// M ~ I² (поле выводится из тока якоря, как у сериесного двигателя), а у
	// tractionGenerator в DV нет входа возбуждения — `EXCITATION`
	// объявлен READONLY_OUT, а excitationMultiplier у TractionMotorSet
	// лежит в сериализованном поле. Командовать ослаблением поля через
	// порты нельзя в принципе, поэтому настоящих ступеней ПП/ОП1/ОП2
	// на ТЭ-3 не было никогда.
	//
	// Остальное префаба — паспортное (редуктор 4,4118, колесо 1050 мм,
	// дизель 400/850 — последнее правит PatchDiesel, остальное лежит в
	// бандле и дополнительно enforced через CclPassportPatch).
	//
	// Поэтому момент на колёсах считает наша паспортная модель и пишется
	// прямо в traction.TORQUE_IN — последний вход перед физикой поезда.
	// Ванильный дроссель при этом продолжает крутить дизель, так что звук,
	// топливо и отказы остаются штатными.
	//
	// Про «либо удваивало тягу, либо душило до нуля»: запись идёт не когда
	// попало, а из TickEvent симуляции, который срабатывает после
	// отработки всех SimComponent секции. Иначе TransmissionFixedGear
	// успевает затереть наше значение тем же кадром, и результат скакал
	// между «наша тяга» и «наша плюс ванильная». Сейчас порядок жёсткий:
	// сначала все компоненты, потом мы.
	public class TractionOverride : MonoBehaviour
	{
		private TrainCar car;

		// Скорость по формуле игры, см. VanillaSpeed.
		private VanillaSpeed speedFeeder;

		// ---------------- Порты ----------------
		private static readonly string[] WheelSpeedPortIds = { "traction.WHEEL_SPEED_KMH_EXT_IN" };
		// Остальные два порта того же фидера. Нужны, чтобы взять на себя
		// скорость, когда штатный TractionPortsFeeder не работает.
		private static readonly string[] ForwardSpeedPortIds = { "traction.FORWARD_SPEED_EXT_IN" };
		private static readonly string[] WheelRpmPortIds = { "traction.WHEEL_RPM_EXT_IN" };

		// Все порты, которыми в игре может передаваться скорость. Нужны для
		// диагностики: спидометр в кабине привязан к конкретному порту из
		// ccl_bundle через IndicatorPortReader.portId, и по коду это не
		// видно. Смотрим, кто из них вообще живой и что в нём лежит.
		private static readonly string[] SpeedProbePortIds =
		{
			"traction.WHEEL_SPEED_KMH_EXT_IN",
			"traction.WHEEL_RPM_EXT_IN",
			"traction.FORWARD_SPEED_EXT_IN",
			"traction.WHEEL_SPEED_KMH",
			"traction.WHEEL_RPM",
			"traction.FORWARD_SPEED",
			"traction.SPEED",
			"wheelset.WHEEL_RPM",
			"bogie.WHEEL_RPM",
		};

		private static readonly string[] TorqueInPortIds = { "traction.TORQUE_IN" };
		private static readonly string[] DriverThrottlePortIds = { "throttle.EXT_IN" };
		private static readonly string[] ThrottleNotchPortIds = { "throttlePower.NOTCH" };
		private static readonly string[] EngineRpmPortIds = { "de.RPM" };
		private static readonly string[] EngineOnPortIds = { "de.ENGINE_ON" };
		// Только для отчёта в лог: что показывает штатная цепь, пока её
		// момент перекрыт нашим. Нужно, чтобы видеть расхождение.
		private static readonly string[] VanillaTorquePortIds = { "transmission.TORQUE_OUT" };
		// Вход редуктора: стоит между нашим tm.TORQUE_OUT и снятием
		// момента. Нужен, чтобы найти, где рвётся цепочка, когда
		// transmission.TORQUE_OUT показывает ноль при записанном моменте.
		private static readonly string[] GearTorqueInPortIds = { "transmission.TORQUE_IN" };
		private static readonly string[] VanillaVoltsPortIds = { "tractionGenerator.VOLTAGE" };
		private static readonly string[] VanillaAmpsPortIds = { "tm.TOTAL_AMPS" };
		private static readonly string[] WorkingMotorsPortIds = { "tm.WORKING_TRACTION_MOTORS" };
		private static readonly string[] ContactorPortIds = { "tm.CONTACTOR_TRANSITION" };
		private static readonly string[] TmsStatePortIds = { "tm.TMS_STATE" };
		private static readonly string[] GearRatioPortIds = { "transmission.GEAR_RATIO" };
		private static readonly string[] TmRpmPortIds = { "tmRpmCalculator.TM_RPM" };
		private static readonly string[] MaxRpmPortIds = { "de.MAX_RPM" };
		private static readonly string[] IdleRpmNormPortIds = { "de.IDLE_RPM_NORMALIZED" };
		private static readonly string[] MaxAmpsPerTmPortIds = { "tm.MAX_AMPS_PER_TM" };

		// Реальная ступень поля, которую выбрал штатный SimulateTransition.
		// Это источник истины: переключением занимается игра, по оборотам
		// двигателя и с гистерезисом, а мы только читаем результат.
		private static readonly string[] ActiveConfigPortIds = { "tm.ACTIVE_CONFIGURATION" };

		// Тумблер «Управление переходом»: включает ослабление поля ТЭД.
		// Выключен — ступени ОП1/ОП2 не работают, едем на полном поле.
		private static readonly string[] FieldWeakTogglePortIds = { FieldSteps.TransitionSwitchPortId };

		// Куда пишем собственный момент. Это выходные валы мотор-комплекта:
		// у него свой TractionMotorSet с окончанием TORQUE_OUT, а передаточное
		// отношение редуктора и порт traction находятся уже за ними. Перебор
		// по признаку в имени, потому что один мотор-комплект может
		// обслуживать несколько валов и их число заранее неизвестно.
		private static readonly string[] MotorTorqueOutHint = { "tm.TORQUE_OUT", "tmM.TORQUE_OUT" };

		// Лимиты штатного генератора. Их обнуление — обязательная часть
		// перехвата: пока генератор в силе, штатная цепь продолжает резать
		// момент, и наше значение живёт только один-два тика. Обнуляем их
		// каждый кадр, ровно как это делала старая версия мода.
		private static readonly string[] GenPowerLimitPortIds =
			{ "tractionGenerator.EXTERNAL_POWER_LIMIT_EXT_IN" };
		private static readonly string[] GenCurrentLimitPortIds =
			{ "tractionGenerator.EXTERNAL_CURRENT_LIMIT_EXT_IN" };

		// Реверсор. Знак момента берём из него: вперёд — плюс, назад — минус,
		// нейтраль — ноль. Без этого локомотив умеет только тянуть вперёд,
		// а у ТЭ-3 есть ходовая в обе стороны.
		private static readonly string[] ReverserPortIds =
			{ "reverser.Control_EXT_IN", "ext_reverser.EXT_IN", "reverser.EXT_IN" };

		private FastPort genPowerLimitPort;
		private FastPort genCurrentLimitPort;
		private FastPort reverserPort;

		// Порты горячего пути. Раньше каждый из них искался через Find
		// (цепочка словарных поисков) на каждый тик: ActiveConfiguration и
		// TM_RPM — в каждом ApplyTraction, GEAR_RATIO — в каждом
		// TractionMotorSet.Tick каждого мотор-комплекта, порты скорости —
		// там же. Ссылку на порт кэшируем один раз при резолве: значение
		// читается всё так же свежим через Get(), уходит только поиск.
		// Если порт не нашёлся при резолве (sim ещё собирается), пробуем
		// снова при первом обращении — семантика та же, что у Find.
		private FastPort activeConfigPort;
		private FastPort tmRpmPort;
		private FastPort speedOutPort;
		private FastPort fwdOutPort;
		private FastPort rpmOutPort;
		private FastPort gearTorqueInPort;
		private FastPort gearTorqueOutPort;
		private FastPort gearRatioCachedPort;

		// Выходные валы мотор-комплекта этой секции.
		private readonly List<FastPort> motorTorquePorts = new List<FastPort>();

		private FastPort wheelSpeedPort;
		private FastPort torqueInPort;
		private FastPort driverThrottlePort;
		private FastPort throttleNotchPort;
		private FastPort engineRpmPort;
		private FastPort engineOnPort;
		private FastPort vanillaTorquePort;
		private FastPort vanillaVoltsPort;
		private FastPort vanillaAmpsPort;
		private FastPort workingMotorsPort;
		private FastPort contactorPort;
		private FastPort tmsStatePort;
		private FastPort fieldWeakTogglePort;

		// Живые секции с собственной тягой. Вызывающий их Harmony-постфикс
		// не знает ни про какие объекты Unity, поэтому список статический:
		// каждая секция встаёт в него сама при старте и снимается при
		// уничтожении.
		private static readonly List<TractionOverride> live = new List<TractionOverride>();

		// Сработал ли хоть раз постфикс TractionMotorSet.Tick. Пока не
		// сработал, момент пишется запасным путём — напрямую в
		// traction.TORQUE_IN, чтобы локомотив не остался без тяги, если
		// патч по какой-то причине не применился.
		// Постфикс мотор-комплекта сработал ДЛЯ ЭТОЙ секции (вызвал InjectTorque).
		// Флаг не должен быть один статический на всех: первый же постфикс ЛЮБОГО
		// локомотива в игре гасил запасной путь для ВСЕХ секций, и секция без найденных
		// валов оставалась без тяги.
		private bool myPostfixSeen;

		public static void InjectTorqueToMotorSets()
		{
			if (!Te3Net.IsAuthority)
				return;
			for (int i = 0; i < live.Count; i++)
			{
				TractionOverride o = live[i];
				if (o == null || !o.enabled)
					continue;
				if (!Te3Net.LocomotiveCanUseTraction(o.car))
				{
					o.CutPowerForCoasting();
				}
				else if (Te3Sections.Behavior(o.car)?.SectionThermalLoadCutout == true)
				{
					o.CutMotorTorque();
				}
				else if (o.injectReady && Enabled())
				{
					o.InjectTorque();
					o.myPostfixSeen = true;
				}
			}
		}

		private bool injectReady;

		internal void CutPowerForCoasting()
		{
			if (!portsReady)
				ResolvePorts();
			cachedNotch = 0;
			cachedReverser = 0.5f;
			driverThrottlePort?.Set(0f);
			CutMotorTorque();
		}

		private void CutMotorTorque()
		{
			if (!portsReady)
				ResolvePorts();
			smoothedForceN = 0f;
			appliedTorqueNm = 0f;
			wheelForceN = 0f;
			foreach (FastPort motorTorque in motorTorquePorts)
				motorTorque.Set(0f);
			torqueInPort?.Set(0f);
		}

		private bool portsReady;
		private bool portsLogged;

		// ---------------- Хук на событие симуляции ----------------
		private object flow;
		private EventInfo flowTickEvent;
		private Action tickHandler;
		private bool tickHooked;
		private float lastHookAttempt = -100f;

		// ---------------- Дизель и калибровка ----------------
		// Калибровка вынесена в Te3TractionCalibration.
		private Te3TractionCalibration calibration;

		// ---------------- Состояние модели ----------------
		private readonly TractionModel model = new TractionModel();
		private FieldMode fieldMode = FieldMode.PP;
		private FieldMode lastFieldMode = FieldMode.PP;
		private bool lastFieldWeakToggle;
		private int notch;
		private int lastNotch;
		private float engineOnTime = -1f;

		// ---------------- Результаты для приборов и лога ----------------
		private float speedKmh;
		private float dieselRpm;
		private float wheelForceN;
		private float motorAmpsA;
		private float motorVoltsV;
		private float genVoltsV;
		private float genAmpsA;
		private float appliedTorqueNm;
		private bool engineOn;

		private float lastLogTime = -100f;
		private int fallbackTicks;
		private int torqueTicks;

		// Кэш положений рукояtek при выходе из кабины.
		private int cachedNotch = 0;
		private float cachedReverser = 0.5f;
		private bool playerInCab = true;

		// ---------------- Паспортный сверочный лог ----------------
		// Скорости, на которых засекаем время разгона от трогания: 20 —
		// длительный режим, 36,8/69,4 — переходы ПП/ОП1/ОП2, 98,7 —
		// конструкционная (2200 об/мин ТЭД при редукторе 4,4118).
		private static readonly float[] RunMilestonesKmh = { 20f, 36.8f, 69.4f, 98.7f };
		private static readonly string[] RunMilestoneNames =
			{ "20 (длит.)", "36,8 (ПП→ОП1)", "69,4 (ОП1→ОП2)", "98,7 (v_констр)" };
		private float runStartTime = -1f;
		private int runMilestoneIndex = -1;

		// Считает ли компонент прямо сейчас. Приборы берут его значения только
		// когда это так: выключатель «своя тяга» в настройках мог оставить
		// компонент на секции с нулями вместо живых данных.
		//
		// Проверка Enabled() обязательна: если выключатель щёлкнуть в GUI
		// прямо в игре, хук и счётчики остаются в памяти, и без неё приборы
		// продолжили бы читать застывшие значения модели вместо ванильных.
		public bool IsActive
		{
			get { return Enabled() && (tickHooked || fallbackTicks > 0); }
		}

		// Собственная тяга не должна вставать стеной: момент поднимаем
		// плавно (иначе удар при включении приборов), а сбрасываем быстро
		// (иначе локомотив «тянет» после снятия ручки).
		private const float ForceRiseTimeS = 0.7f;
		private const float ForceFallTimeS = 0.3f;

		public static void Attach(TrainCar target)
		{
			if (target == null || target.GetComponent<TractionOverride>() != null)
			{
				return;
			}
			target.gameObject.AddComponent<TractionOverride>();
		}

		private void Start()
		{
			car = GetComponent<TrainCar>();
			if (car == null)
			{
				TE3Log.Write("ТЯГА", "секция без TrainCar, своя тяга отключена");
				enabled = false;
				return;
			}
body = car.rb;
			// Скорость считаем сами ровно по формуле штатного
			// TractionPortsFeeder: на этой секции он удаляет себя при
			// инициализации, и порт остаётся нулём. Формула та же, поэтому
			// спидометр игры и приборы сойдутся.
			speedFeeder = new VanillaSpeed(car);
			live.Add(this);
		// Фактическая масса секции нужна модели для сцепления и
		// сопротивления.
		//
		// Брать car.rb.mass нельзя: DV намеренно делит массу между кузовом
		// и тележками (TrainMassController.UpdateTrainCarMass, строка 111):
		//
		//   car.rb.mass   = TotalMass * 0.5f
		//   bogie.rb.mass = TotalMass * 0.5f / Bogies.Length
		//
		// поэтому у кузова ровно половина секции. В логе это и было видно:
		// масса=65923 кг при паспортных 126 т, то есть вдвое меньше. На такой
		// массе модель вдвое завышала ускорение и вдвое занижала предел
		// сцепления. Берём общую массу секции.
		float sectionMass = ReadTotalSectionMassKg(car);
		if (sectionMass > 1000f)
		{
			model.ActualSectionMassKg = sectionMass;
		}
		TE3Log.Write("ТЯГА", "своя тяга подключена: " + car.gameObject.name
			+ ", масса секции=" + (model.ActualSectionMassKg / 1000f).ToString("F1") + " т"
			+ " (кузов=" + (body != null ? body.mass : 0f).ToString("F0") + " кг"
			+ " + тележки, паспорт=" + (car.massController != null
				? car.massController.CarMass : 0f).ToString("F0") + " кг"
			+ " + груз/ресурсы=" + (car.massController != null
				? car.massController.CargoMass + car.massController.ResourcesMass : 0f).ToString("F0") + " кг)");
		LogBodyState("исходное");
		calibration = new Te3TractionCalibration(car, model);
	}

	// Полная масса секции: кузов плюс тележки, плюс груз и ресурсы.
	// TrainMassController.TotalMass — уже собранная DV величина, поэтому
	// берём её, а если контроллер ещё не готов, складываем вручную тем же
	// раскладом, что и у игры.
	private static float ReadTotalSectionMassKg(TrainCar c)
	{
		if (c == null)
		{
			return 0f;
		}
		try
		{
			if (c.massController != null && c.massController.TotalMass > 1000f)
			{
				return c.massController.TotalMass;
			}
		}
		catch (System.Exception)
		{
			// Контроллер массы может быть ещё не создан — не критично.
		}
		float sum = c.rb != null ? c.rb.mass : 0f;
		if (c.Bogies != null)
		{
			for (int i = 0; i < c.Bogies.Length; i++)
			{
				if (c.Bogies[i] != null && c.Bogies[i].rb != null)
				{
					sum += c.Bogies[i].rb.mass;
				}
			}
		}
		return sum > 1000f ? sum : 0f;
	}


		// ---------------- Сон вагона ----------------
		// Главная причина, по которой локомотив не трогается. DV умеет
		// усыплять стоящие вагоны: TrainCar.ForceSleep(true) ставит
		// rb.useGravity = false, обнуляет скорость и вызывает rb.Sleep(),
		// после чего сила на колёсах не даёт ничего. Штатно вагон будят
		// только сцепка/расцепка и смена тормозов (AwakeCarOnCouple,
		// AwakeCarOnBrakingFactorChanged) — по дросселю его будит нативный
		// TrainPhysics. Мы пишем момент прямо в порт и нативный путь не
		// задействован, поэтому разбудить вагон должны мы сами.
		private Rigidbody body;
		private float lastWakeTime = -100f;
		private float periodicStateTime;
		private float lastBodyLogTime = -100f;
		private bool bodyStateLogged;

		// Просыпаем вагон, пока сами держим тягу. Интервал нужен, чтобы
		// не дёргать физику каждый кадр: толчок от разгона длится долю
		// секунды, а как только скорость появилась, вагон перестаёт быть
		// «стоящим» и штатный оптимизатор больше его не усыпит.
		private const float WakeIntervalS = 0.1f;

		private void KeepCarAwake()
		{
			if (car == null)
			{
				return;
			}
			if (body == null)
			{
				body = car.rb;
				if (body == null)
				{
					return;
				}
			}
			if (wheelForceN <= 0f)
			{
				return;
			}
			if (Time.time - lastWakeTime < WakeIntervalS)
			{
				return;
			}
			// Спит или отключена гравитация — значит физика вагона выключена.
			if (body.IsSleeping() || !body.useGravity)
			{
				lastWakeTime = Time.time;
				bool wasSleeping = body.IsSleeping();
				try
				{
					car.ForceOptimizationState(sleep: false);
					TE3Log.Write("ТЯГА", "вагон разбужен для тяги: " + car.gameObject.name
						+ " (спал=" + wasSleeping + ", гравитация была выключена)");
				}
				catch (Exception e)
				{
					TE3Log.Write("ТЯГА", "не удалось разбудить вагон: "
						+ e.GetType().Name + " " + e.Message);
					lastWakeTime = Time.time + 1f;
				}
			}
		}

		// Диагностика физики вагона: без неё в логе видно только момент,
		// а поезд всё равно стоит, и непонятно почему.
		private void LogBodyState(string reason)
		{
			if (car == null)
			{
				return;
			}
			Rigidbody rb = car.rb;
			if (rb == null)
			{
				TE3Log.Write("ТЯГА", "у вагона нет Rigidbody (" + reason + ")");
				return;
			}
			TE3Log.Write("ТЯГА", "физика вагона (" + reason + "): масса="
				+ rb.mass.ToString("F0") + " кг"
				+ " спит=" + rb.IsSleeping()
				+ " гравитация=" + rb.useGravity
				+ " кинематический=" + rb.isKinematic
				+ " скорость=" + (rb.velocity.magnitude * 3.6f).ToString("F2") + " км/ч"
				// Не тяга, а квадрат скорости в точке кузова: поле
				// GetPointVelocity(Vector3.zero).sqrMagnitude. Раньше оно
				// печаталось как «тяга=» и сбивало с толку при разборе.
				+ " v²=" + rb.GetPointVelocity(Vector3.zero).sqrMagnitude.ToString("F4")
				+ " ограничения=" + rb.constraints
				+ " bogies=" + (car.Bogies == null ? 0 : car.Bogies.Length)
				+ " isStationary=" + car.isStationary
				+ " позиция=" + rb.position.ToString("F1")
				+ DescribeBrakes());
			lastBodyLogTime = Time.time;
			bodyStateLogged = true;
		}

		// Тормоза. Момент на колёсах может быть полным, а вагон при этом
		// стоит: DV держит его тормозной силой, и никакая тяга её не
		// преодолеет. Поэтому в тот же отчёт добавляем состояние рабочих
		// тормозов — иначе причина неподвижности снова остаётся за кадром.
		private string DescribeBrakes()
		{
			try
			{
				if (car.brakeSystem == null)
				{
					return " тормоза: нет BrakeSystem";
				}
				DV.Simulation.Brake.BrakeSystem bs = car.brakeSystem;
				string s = " тормоза: цилиндр=" + bs.brakeCylinderPressure.ToString("F2")
					+ " доля=" + bs.brakingFactor.ToString("F2")
					+ " ручник=" + bs.handbrakePosition.ToString("F2");
				if (bs.brakeset != null)
				{
					s += " вентилей=" + bs.brakeset.numEnabledTrainBrakeValves
						+ " утечек=" + bs.brakeset.isLeaking
						+ " ручникПрименён=" + bs.brakeset.anyHandbrakeApplied;
				}
				return s;
			}
			catch (Exception e)
			{
				return " тормоза: не прочитаны (" + e.GetType().Name + ")";
			}
		}

		private void OnDestroy()
		{
			// Секция исчезла — её не должен видеть постфикс мотор-комплекта.
			live.Remove(this);
			UnhookTick();
			// Иначе разобранная карта портов и SimulationFlow мёртвой
			// секции висят в статическом кэше до конца сессии.
			SimPortReader.Forget(car);
		}

		// ---------------- Обновление ----------------

		private void FixedUpdate()
		{
			// Свою тягу считает только авторитетный узел (хост/одиночная
			// игра): на клиентах момент приходит из симуляции хоста.
			if (!Te3Net.IsAuthority)
			{
				return;
			}
			if (!Enabled() || !Te3Net.LocomotiveCanUseTraction(car))
			{
				return;
			}
			if (!portsReady && !ResolvePorts())
			{
				return;
			}
			EnsureTickHook();
			// Отслеживаем выход из кабины / вход в неё для кэширования рукояtek.
			bool inCab = car != null && car.loadedInterior != null;
			if (inCab && !playerInCab)
			{
				playerInCab = true;
				// После пересоздания интерьера порты сбрасываются в дефолт (0).
				// Возвращаем кэшированные позиции, чтобы не терять управление.
				if (cachedNotch > 0 && driverThrottlePort != null)
				{
					driverThrottlePort.Set(cachedNotch / 16f);
					TE3Log.Write("ТЯГА", "восстановлен кэш notch=" + cachedNotch
						+ " при входе в кабину");
				}
				if (cachedReverser >= 0f && reverserPort != null)
				{
					reverserPort.Set(cachedReverser);
					TE3Log.Write("ТЯГА", "восстановлен кэш reverser=" + cachedReverser.ToString("F2")
						+ " при входе в кабину");
				}
			}
			else if (!inCab && playerInCab)
			{
				playerInCab = false;
				cachedNotch = ReadCabNotch();
				cachedReverser = reverserPort != null ? reverserPort.Get() : 0.5f;
				TE3Log.Write("ТЯГА", "игрок покинул кабину, кэшируем: notch=" + cachedNotch + " reverser=" + cachedReverser.ToString("F2"));
			}
			// Модель считаем ОДНО раз за тик — из TickEvent симуляции (правильный порядок записи,
			// после всех SimComponent). Если хук на TickEvent не встал (не нашлось событие),
			// считаем из FixedUpdate — тогда двойного расчёта не получится.
			if (!tickHooked)
			{
				ApplyTraction(Time.fixedDeltaTime);
			}
			// Запасной путь на случай, если постфикс мотор-комплекта не
			// применился. Основной путь — из постфикса.
			InjectTorqueFallback();
			// Вагон будим из FixedUpdate: момент на колёсах есть, а физика
			// вагона ещё спит, и DV гасит всё, пока isStationary.
			KeepCarAwake();
			periodicStateTime += Time.fixedDeltaTime;
			if (periodicStateTime >= 1f)
			{
				periodicStateTime = 0f;
				// Пока вагон стоит под тягой или спит — состояние интересует
				// каждый такт. Когда поехал, хватает отчёта раз в пять секунд.
				bool stuck = car != null && body != null
					&& (body.IsSleeping() || !body.useGravity
						|| Mathf.Abs(body.velocity.magnitude * 3.6f) < 0.05f);
				if (stuck || !bodyStateLogged || Time.time - lastBodyLogTime >= 5f)
				{
					LogBodyState(wheelForceN > 0f ? "под тягой" : "без тяги");
				}
			}
		}

		public static bool Enabled()
		{
			return Te3Net.SimulationSettings?.OwnTraction == true;
		}

		private FastPort Find(string[] ids)
		{
			for (int i = 0; i < ids.Length; i++)
			{
				FastPort port;
				if (SimPortReader.TryGet(car, ids[i], out port))
				{
					return port;
				}
			}
			return null;
		}

		private bool ResolvePorts()
		{
			torqueInPort = Find(TorqueInPortIds);
			if (torqueInPort == null)
			{
				// Писать некуда, ждать бессмысленно.
				return false;
			}
			wheelSpeedPort = Find(WheelSpeedPortIds);
			driverThrottlePort = Find(DriverThrottlePortIds);
			throttleNotchPort = Find(ThrottleNotchPortIds);
			engineRpmPort = Find(EngineRpmPortIds);
			engineOnPort = Find(EngineOnPortIds);
			vanillaTorquePort = Find(VanillaTorquePortIds);
			vanillaVoltsPort = Find(VanillaVoltsPortIds);
			vanillaAmpsPort = Find(VanillaAmpsPortIds);
			workingMotorsPort = Find(WorkingMotorsPortIds);
			contactorPort = Find(ContactorPortIds);
			tmsStatePort = Find(TmsStatePortIds);
			fieldWeakTogglePort = Find(FieldWeakTogglePortIds);
			genPowerLimitPort = Find(GenPowerLimitPortIds);
			genCurrentLimitPort = Find(GenCurrentLimitPortIds);
			reverserPort = Find(ReverserPortIds);
			// Горячий путь — резолвим сразу, чтобы в тике не искать.
			activeConfigPort = Find(ActiveConfigPortIds);
			tmRpmPort = Find(TmRpmPortIds);
			speedOutPort = Find(WheelSpeedPortIds);
			fwdOutPort = Find(ForwardSpeedPortIds);
			rpmOutPort = Find(WheelRpmPortIds);
			gearTorqueInPort = Find(GearTorqueInPortIds);
			gearTorqueOutPort = Find(VanillaTorquePortIds);
			gearRatioCachedPort = Find(GearRatioPortIds);
			ResolveMotorTorquePorts();

			portsReady = true;
			if (!portsLogged)
			{
				portsLogged = true;
				TE3Log.Write("ТЯГА", "порты: момент=" + Describe(torqueInPort)
					+ " скорость=" + Describe(wheelSpeedPort)
					+ " дроссель=" + Describe(driverThrottlePort)
					+ " notches=" + Describe(throttleNotchPort)
					+ " RPM=" + Describe(engineRpmPort)
					+ " пуск=" + Describe(engineOnPort)
					+ " ванильный момент=" + Describe(vanillaTorquePort)
					+ " U_gen=" + Describe(vanillaVoltsPort)
					+ " I_сум=" + Describe(vanillaAmpsPort)
					+ " ТЭД=" + Describe(workingMotorsPort)
					+ " переход=" + Describe(contactorPort)
					+ " TMS=" + Describe(tmsStatePort)
					+ " поле=" + Describe(fieldWeakTogglePort)
					+ Environment.NewLine
					+ "перехват: валов мотор-комплекта=" + motorTorquePorts.Count
					+ " [" + string.Join(", ", motorTorquePorts.ConvertAll(p => p.PortId).ToArray()) + "]"
					+ " лимит мощности=" + Describe(genPowerLimitPort)
					+ " лимит тока=" + Describe(genCurrentLimitPort)
					+ " реверсор=" + Describe(reverserPort));
			}
			return true;
		}

		// Выходные валы мотор-комплекта находим по имени порта: любой
		// TORQUE_OUT, у которого в имени нет TRANS, GEAR и WHEEL, —
		// это вал TractionMotorSet. Отдельный редуктор (transmission) и
		// колёсные узлы исключаем явно, иначе момент уедет не туда.
		private void ResolveMotorTorquePorts()
		{
			motorTorquePorts.Clear();
			Dictionary<string, FastPort> all = SimPortReader.GetAll(car);
			if (all != null)
			{
				foreach (KeyValuePair<string, FastPort> kv in all)
				{
					string up = kv.Key.ToUpperInvariant();
					if (!up.EndsWith("TORQUE_OUT"))
					{
						continue;
					}
					if (up.Contains("TRANS") || up.Contains("GEAR") || up.Contains("WHEEL"))
					{
						continue;
					}
					motorTorquePorts.Add(kv.Value);
				}
			}
			if (motorTorquePorts.Count == 0)
			{
				// Запасной путь: точные имена из подсказки.
				for (int i = 0; i < MotorTorqueOutHint.Length; i++)
				{
					FastPort p = Find(MotorTorqueOutHint);
					if (p == null)
					{
						break;
					}
					motorTorquePorts.Add(p);
					break;
				}
			}
			motorTorquePorts.Sort((a, b) => string.CompareOrdinal(a.PortId, b.PortId));
			// Постфикс мотор-комплекта имеет смысл только когда есть куда
			// писать. Если валы не нашлись, остаётся запасной путь.
			injectReady = motorTorquePorts.Count > 0;
			if (!injectReady && !injectWarned)
			{
				injectWarned = true;
				TE3Log.Write("ТЯГА", "ОШИБКА: не найден ни один вал мотор-комплекта (TORQUE_OUT)"
					+ " — собственный момент уйдёт в traction.TORQUE_IN запасным путём");
			}
		}

		private bool injectWarned;

		// Разово, после того как порты найдены, выкладываем в лог весь граф
		// моментов и сил секции: имя порта, тип, значение и с кем он
		// соединён. Без этого приходится гадать, куда писать момент:
		// у traction.TORQUE_IN пустой Tick, и похоже, что его вообще
		// никто не читает — запись проходит без ошибки, но поезд не
		// трогается. Список покажет, какой порт действительно ведёт
		// момент на колёса.
		private void DumpTorqueGraph()
		{
			if (torqueGraphDumped || flow == null)
			{
				return;
			}
			torqueGraphDumped = true;
			try
			{
				FieldInfo allPortsField = flow.GetType().GetField("AllPorts",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				IList ports = allPortsField != null ? allPortsField.GetValue(flow) as IList : null;
				if (ports == null)
				{
					TE3Log.Write("ПОРТ", "граф моментов недоступен: нет AllPorts");
					return;
				}
				System.Text.StringBuilder sb = new System.Text.StringBuilder();
				int found = 0;
				for (int i = 0; i < ports.Count; i++)
				{
					object port = ports[i];
					if (port == null)
					{
						continue;
					}
					Type pt = port.GetType();
					string pid = (string)pt.GetField("id", BindingFlags.Instance | BindingFlags.Public).GetValue(port);
					if (pid == null || pid.IndexOf("TORQUE", StringComparison.OrdinalIgnoreCase) < 0
						&& pid.IndexOf("FORCE", StringComparison.OrdinalIgnoreCase) < 0)
					{
						continue;
					}
					object typeValue = pt.GetField("type", BindingFlags.Instance | BindingFlags.Public).GetValue(port);
					object valValue = pt.GetField("value", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(port);
					object connValue = pt.GetField("connectedPort", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(port);
					string conn = connValue == null ? "-"
						: (string)connValue.GetType().GetField("id", BindingFlags.Instance | BindingFlags.Public).GetValue(connValue);
					sb.AppendLine("    " + pid + " [" + typeValue + "] = " + valValue + "  -> " + conn);
					found++;
				}
				TE3Log.Write("ПОРТ", "граф моментов/сил, портов=" + found + Environment.NewLine + sb);
			}
			catch (Exception e)
			{
				TE3Log.Write("ПОРТ", "граф моментов не снят: " + e.GetType().Name + " " + e.Message);
			}
		}

		private bool torqueGraphDumped;

		private static string Describe(FastPort port)
		{
			return port == null ? "нет" : port.Kind + "/" + port.ValueKind;
		}

		// Хук на TickEvent симуляции: единственное место, где наш момент
		// не затрут ванильным.
		private void EnsureTickHook()
		{
			if (tickHooked)
			{
				return;
			}
			if (Time.time - lastHookAttempt < 1f)
			{
				return;
			}
			lastHookAttempt = Time.time;
			object candidate;
			if (!SimPortReader.TryGetFlow(car, out candidate) || candidate == null)
			{
				return;
			}
			EventInfo evt = candidate.GetType().GetEvent("TickEvent",
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (evt == null)
			{
				TE3Log.Write("ТЯГА", "у симуляции нет TickEvent, момент пишется в FixedUpdate");
				return;
			}
			if (tickHandler == null)
			{
				tickHandler = OnSimTick;
			}
			try
			{
				evt.AddEventHandler(candidate, tickHandler);
				flow = candidate;
				flowTickEvent = evt;
				tickHooked = true;
				TE3Log.Write("ТЯГА", "момент пишется из TickEvent симуляции, порядок жёсткий");
				DumpTorqueGraph();
			}
			catch (Exception ex)
			{
				TE3Log.Write("ТЯГА", "TickEvent не подписался: " + ex.GetType().Name
					+ ", момент пишется в FixedUpdate");
				flow = null;
				flowTickEvent = null;
			}
		}

		private void UnhookTick()
		{
			if (flow != null && flowTickEvent != null && tickHandler != null)
			{
				try
				{
					flowTickEvent.RemoveEventHandler(flow, tickHandler);
				}
				catch (Exception ex)
				{
					TE3Log.Write("ТЯГА", "TickEvent не отписался: " + ex.GetType().Name);
				}
			}
			flow = null;
			flowTickEvent = null;
			tickHandler = null;
			tickHooked = false;
		}

		private void OnSimTick()
		{
			// Свою тягу считает только авторитетный узел (хост/сингл):
			// на клиенте момент приходит из симуляции хоста, и наш запись дрался бы с ней.
			if (!Te3Net.IsAuthority || !Enabled() || !Te3Net.LocomotiveCanUseTraction(car))
			{
				return;
			}
			ApplyTraction(Time.fixedDeltaTime);
		}

		// Дельту тика берём из Time.fixedDeltaTime (событие TickEvent
		// параметров не имеет). Это эквивалентно фиксированному шагу 0.02 с
		// при стандартном FixedUpdate 50 Гц, но корректно работает при
		// любом реальном шаге симуляции.
		private const float SimDeltaSFallback = 0.02f;

		// ---------------- Собственная тяга ----------------

		private void ApplyTraction(float delta)
		{
			calibration.Calibrate();

			// Скорость — ровно та, которую считает игра.
			//
			// Раньше здесь стояло speedKmh = Read(wheelSpeedPort), а при
			// мёртвом порте — модуль rb.velocity. Оба числа неверные:
			// модуль вектора на уклоне больше продольной скорости, а главное
			// в нём нет прбуксовки, которую TractionPortsFeeder подмешивает
			// в отдаваемое значение. На пробуксовке игровой спидометр
			// показывает 30 км/ч, а модуль кузова — 53, и это не расхождение
			// приборов, а реальное буксование: модель просит 1304 кВт на
			// секцию, а фактическое ускорение 0,168 м/с² против расчётных
			// 0,632. Теперь скорость считает VanillaSpeed — полная копия
			// TractionPortsFeeder.cs:52-80, и модель, и приборы, и порт
			// игры берут одно и то же число.
			float portKmh = Read(wheelSpeedPort);
			float bodyKmh = Mathf.Abs(speedFeeder.ForwardSpeedMs) * 3.6f;
			speedKmh = speedFeeder.Tick(delta);
			if (Mathf.Abs(bodyKmh) > 0.5f)
			{
				speedFeeder.Diagnose();
			}
			PublishSpeed(portKmh, bodyKmh);

			// Масштаб «обороты ТЭД на 1 км/ч» меряем по игре, а не считаем
			// по паспортной геометрии: см. TractionModel.MotorRpmPerKmh.
			model.LearnMotorRpmPerKmh(ReadMotorRpm(), speedKmh);

			dieselRpm = Read(engineRpmPort);
			engineOn = Read(engineOnPort) > 0.5f;
			if (engineOn)
			{
				if (engineOnTime < 0f)
				{
					engineOnTime = 0f;
					fieldMode = FieldMode.PP;
					lastFieldMode = FieldMode.PP;
					smoothedForceN = 0f;
				}
				engineOnTime += delta;
			}
			else
			{
				engineOnTime = -1f;
				fieldMode = FieldMode.PP;
				lastFieldMode = FieldMode.PP;
			}

			// Позиция главной рукоятки. Своего крана у мода нет, поэтому
			// квантуем тот дроссель, который двигает кто-то со стороны игры.
			lastNotch = notch;
			notch = ReadNotch();
			float demand = model.DemandForNotch(notch);

			fieldMode = notch > 0 && FieldSteps.AllowsWeakening(fieldWeakTogglePort)
				? model.FieldModeForSpeed(speedKmh, fieldMode)
				: FieldMode.PP;

			// Рабочая точка считается одним куском: тяга, напряжение на ТЭД и
			// ток ТЭД связаны через момент M = kФ · Ф · I, и если считать их
			// по отдельности, приборы начинают показывать разные значения
			// одного и того же. Плюс поле входит в модель именно отсюда, а не
			// как украшение.
			int workingMotors = FieldSteps.MovementDisabled(car) ? 0
				: workingMotorsPort == null ? model.MotorCount
				: Mathf.Clamp(Mathf.RoundToInt(workingMotorsPort.Get()), 0, model.MotorCount);
			TractionModel.OperatingPoint point = model.Solve(speedKmh, demand, fieldMode, workingMotors);
			// Реверсор в нейтрали — нагрузки нет: дизель молотит по позициям,
			// а тока, напряжения и силы быть не должно (как на настоящем:
			// без вставленной рукоятки реверсора цепь не собирается).
			// Раньше модель показывала ток/напряжение от позиции при
			// нейтральном реверсоре — в кабине горели амперы стоя на месте.
			float reverserDir = ReadReverserDirection();
			bool loaded = engineOn && demand > 0f && Mathf.Abs(reverserDir) > 0.01f
				&& Te3Sections.Behavior(car)?.SectionThermalLoadCutout != true;
			wheelForceN = loaded ? point.forceN : 0f;
			if (!loaded)
			{
				// На холостом ходу и без тяги показываем то, что показывает
				// настоящий тепловоз: ноль тока и ноль напряжения на ТЭД.
				// Обороты дизеля при этом живут своей жизнью (читаются из
				// сима и растут по позициям даже в нейтрали).
				point.forceN = 0f;
				point.powerW = 0f;
				point.motorAmpsA = 0f;
				point.motorVoltsV = 0f;
				point.generatorVoltsV = 0f;
				point.generatorAmpsA = 0f;
			}

			if (workingMotors == 0)
				smoothedForceN = 0f;
			appliedTorqueNm = SmoothTorque(wheelForceN * model.WheelRadiusM, delta);

			// Штатную электрическую цепь глушим, а не «ослабляем».
			//
			// В TractionGenerator.SimulateVoltageControl (строка 154) внешний
			// лимит тока умножается на сопротивление одного ТЭД:
			//
			//   b2 = isInfinity(EXTERNAL_CURRENT_LIMIT) ? +Inf
			//                                      : значение * RодногоТЭД
			//
			// Поэтому +Infinity — это НЕ снятие ограничения, а его отсутствие
			// как внешнего воздействия, то есть ровно то же, что делает
			// AddPort(..., float.PositiveInfinity) в конструкторе генератора.
			// Штатная цепь продолжала жить: 758 А на ТЭД, 2275 А суммарно,
			// 1365 кВт, и локомотив уезжал на ванильной тяге, а наша модель
			// всего лишь подмешивалась поверх неё.
			//
			// Ноль, наоборот, обнуляет b2, и тогда num6 = min(num5, 0) = 0,
			// excitation → 0, напряжение генератора → 0, ток ТЭД → 0 и
			// motorTorqueOut штатно обнуляется. Ровно так поступает старый мод
			// (M62Controller.FixedUpdate, строки 438-439).
			if (genPowerLimitPort != null)
			{
				genPowerLimitPort.Set(0f);
			}
			if (genCurrentLimitPort != null)
			{
				genCurrentLimitPort.Set(0f);
			}

			// Электрика для приборов берётся из той же рабочей точки.
			motorVoltsV = point.motorVoltsV;
			motorAmpsA = point.motorAmpsA;
			genVoltsV = point.generatorVoltsV;
			// Суммарный ток генератора дают только живые ветви: каждая
			// параллельная ветвь при том же напряжении берёт свой ток.
			// Ток одного мотора (приборы) не масштабируем: оставшиеся
			// моторы свой ток берут сполна — в этом и суть перегруза.
			genAmpsA = point.generatorAmpsA
				+ (engineOn ? model.BatteryChargeCurrent(engineOnTime) : 0f);
			if (genAmpsA > model.GeneratorShortTimeCurrentA)
			{
				genAmpsA = model.GeneratorShortTimeCurrentA;
			}
			// Расход топлива намеренно не трогаем: единицы de.FUEL_CONSUMPTION
			// неизвестны, а ошибка масштаба здесь — это пустой бак через
			// несколько минут или вечный запас. Пусть считает штатный
			// SimulateFuel по своей характеристике.
			UpdateAccelerationTimeline();
			LogChanges();
		}

		// Запись собственного момента. Вызывается из постфикса
		// TractionMotorSet.Tick, то есть уже после того, как мотор-комплект
		// посчитал своё значение: наше остаётся последним и уходит на колёса
		// через редуктор и traction штатным путём, а не в обход их.
		//
		// Главное здесь — деление на передаточное отношение.
		// TransmissionFixedGear.Tick устроен так:
		//
		//   torqueOut.Value = torqueIn.Value * gearRatioReadOut.Value * КПД
		//
		// То есть tm.TORQUE_OUT — это момент на ВАЛУ ТЭД, и редуктор
		// домножает его сам. Записывать туда F_кол × r нельзя: на редукторе
		// 4,4118 получится сила в 4,4118 раза больше паспортной. На колёса
		// должен прийти F_кол × r, значит на вал писать
		// F_кол × r / (i_ред × КПД).
		private void InjectTorque()
			{
			if (FieldSteps.MovementDisabled(car))
			{
				CutMotorTorque();
				return;
			}
			if (motorTorquePorts.Count == 0)
			{
				return;
			}
			// Знак хода: вперёд +, назад −, нейтраль 0. Без реверсора
			// локомотив умеет только тянуть вперёд, а ход у ТЭ-3 двусторонний.
			float dir = ReadReverserDirection();
			float total = appliedTorqueNm * dir;
			float gear = calibration.SimGearRatio();
			if (gear < 1f)
			{
				gear = 1f;
			}
			// Момент делим по числу валов и по редуктору: каждый вал
			// обслуживает свою группу колёс, и сумма моментов после
			// домножения редуктором должна дать ровно паспортное F_кол × r.
			float perShaft = total / motorTorquePorts.Count / gear;
			for (int i = 0; i < motorTorquePorts.Count; i++)
			{
				motorTorquePorts[i].Set(perShaft);
			}
			torqueTicks++;
			TraceTorqueChain(perShaft, gear);
		}

		// Где рвётся цепочка момента. По логу от 21:39 одна секция из двух
		// показывала transmission.TORQUE_OUT = 0 при записанных
		// 23,6 кН·м в tm.TORQUE_OUT, то есть момент до колёс не доходил,
		// и второй тепловоз в MU-группе просто не тянул. Оба вала у обеих
		// секций находятся, и injectReady у обоих истинно, значит вопрос
		// не в поиске порта, а в том, что происходит с записанным значением
		// дальше. Поэтому читаем оба конца цепочки сразу после записи и,
		// если редуктор момента не увидел, пишем это один раз в лог.
		private void TraceTorqueChain(float written, float gear)
		{
			// Порог 0,5 кН·м: на десятках ньютонов редуктор отдаёт шум
			// квантования (0,1 записали, 0,5 прочитали) — это не обрыв.
			if (Mathf.Abs(written) < 0.5f)
			{
				return;
			}
			// Проверять цепочку имеет смысл только когда симуляция идёт.
			// На прошлом заезде сработало ложное «момент не доходит до
			// колёс»: вагон ещё спал, гравитация была выключена, симуляция
			// не тикала, TransmissionFixedGear.Tick не выполнялся, и его
			// выход оставался нулём — при полностью исправной цепи.
			if (car == null || car.rb == null || car.rb.IsSleeping()
				|| !car.rb.useGravity || !injectReady || !portsReady)
			{
				return;
			}
			// Порты цепочки закэшированы при резолве: раньше два-три Find
			// шли на каждый моторный тик под нагрузкой.
			if (gearTorqueInPort == null)
			{
				gearTorqueInPort = Find(GearTorqueInPortIds);
			}
			if (gearTorqueOutPort == null)
			{
				gearTorqueOutPort = Find(VanillaTorquePortIds);
			}
			FastPort gearIn = gearTorqueInPort;
			FastPort gearOut = gearTorqueOutPort;
			float seenIn = gearIn != null ? gearIn.Get() : float.NaN;
			float seenOut = gearOut != null ? gearOut.Get() : float.NaN;
			if (!float.IsNaN(seenOut) && Mathf.Abs(seenOut) > 0.5f)
			{
				torqueChainBrokenLogged = false;
				return;
			}
			if (torqueChainBrokenLogged)
			{
				return;
			}
			torqueChainBrokenLogged = true;
			float readBack = motorTorquePorts[0].Get();
			float gearPort = 0f;
			if (gearRatioCachedPort == null)
			{
				gearRatioCachedPort = Find(GearRatioPortIds);
			}
			FastPort gearRatio = gearRatioCachedPort;
			if (gearRatio != null)
			{
				gearPort = gearRatio.Get();
			}
			float observed = !float.IsNaN(seenOut) && Mathf.Abs(seenIn) > 0.01f
				? seenOut / seenIn : 0f;
			TE3Log.Write("ТЯГА", "ЦЕПЬ: записали " + written.ToString("F1")
				+ " кН·м в tm.TORQUE_OUT, там же читается "
				+ readBack.ToString("F1")
				+ ", transmission.TORQUE_IN=" + seenIn.ToString("F1")
				+ ", transmission.TORQUE_OUT=" + seenOut.ToString("F1")
				+ " (ожидалось " + (written * gear).ToString("F1") + ")"
				+ " | порт GEAR_RATIO=" + gearPort.ToString("F3")
				+ " а по факту вышло " + observed.ToString("F3")
				+ " — момент не доходит до колёс");
		}

		private bool torqueChainBrokenLogged;

		// Секция, у которой постфикс мотора-комплекта не сработал ни разу
		// (например, патч не применился), пишет момент напрямую в
		// traction.TORQUE_IN. traction.TORQUE_IN — это уже сторона колёс,
		// редуктор стоит до него, поэтому здесь момент полный, без деления.
		private void InjectTorqueFallback()
			{
			if (myPostfixSeen || motorTorquePorts.Count > 0 || torqueInPort == null)
			{
				return;
			}
			torqueInPort.Set(appliedTorqueNm * ReadReverserDirection());
			// fallbackTicks — реальные записи запасным путём: по ним IsActive решает, жива ли
			// своя тяга без постфикса. Раньше он не инкрементился вообще.
			fallbackTicks++;
			torqueTicks++;
		}

		private float ReadReverserDirection()
		{
			if (reverserPort == null)
			{
				// Порт не нашёлся: считаем, что ход вперёд.
				return 1f;
			}
			// Шкала порта 0..1: 0 — полный задний ход, 0.5 — нейтраль, 1 — полный вперёд.
			// Раньше v < 0.02 считался нейтралью — из-за этого полный задний ход
			// давал нулевой момент, и тяги назад не было вообще.
			// Мёртвая зона — вокруг центра (0.45..0.55), как у контакторов
			// (0.25..0.75 — нейтраль).
			float? command = Te3Sections.Behavior(car)?.RemoteReverser;
			float v = command ?? (playerInCab ? reverserPort.Get() : cachedReverser);
			if (v >= 0.45f && v <= 0.55f)
			{
				return 0f;
			}
			return Mathf.Clamp((v - 0.5f) * 2f, -1f, 1f);
		}

		private float smoothedForceN;

		// Сглаживание момента. Шаг берём от величины цели, а не от
		// текущего значения: иначе у разгона шаг схлопывается в ноль и
		// момент так и не доходит до цели.
		private float SmoothTorque(float targetTorque, float delta)
		{
			if (delta <= 0f)
			{
				smoothedForceN = targetTorque;
				return targetTorque;
			}
			// Поднимаемся медленно, чтобы не было удара, опускаемся быстро,
			// чтобы локомотив не тянул после снятия ручки.
			float rate = targetTorque > smoothedForceN ? ForceRiseTimeS : ForceFallTimeS;
			if (rate <= 0f)
			{
				smoothedForceN = targetTorque;
				return targetTorque;
			}
			// Шаг обязан быть долей от текущего значения, а не от цели.
			// При цели 0 множитель max(|цель|, 1) давал шаг в 0,067 Н·м на
			// тик, то есть 4 Н·м в секунду: со 20 кН·м момент не спадал
			// тысячи секунд и в логе висел намертво. Множим на то, что
			// сейчас реально есть, поэтому и разгон, и спад идут за
			// заданным временем независимо от величины момента.
			float scale = Mathf.Max(Mathf.Max(Mathf.Abs(targetTorque),
				Mathf.Abs(smoothedForceN)), 1f);
			float step = delta / rate * scale;
			smoothedForceN = Mathf.MoveTowards(smoothedForceN, targetTorque, step);
			return smoothedForceN;
		}

		// Число тиков, на которых мы писали момент, и сколько из них
		// пришлось на страховку. Ноль в тиках страховки означает, что
		// момент лёг после всех компонентов и ваниль его не затирает.
		public int TorqueTicks { get { return torqueTicks; } }

		private int ReadNotch()
		{
			float? command = Te3Sections.Behavior(car)?.RemoteThrottle;
			// Если игрока нет в кабине, возвращаем кэшированное положение.
			return command.HasValue ? model.NotchFromThrottle(command.Value)
				: playerInCab ? ReadCabNotch() : cachedNotch;
		}

		private int ReadCabNotch()
		{
			if (driverThrottlePort != null)
			{
				return model.NotchFromThrottle(driverThrottlePort.Get());
			}
			if (throttleNotchPort != null)
			{
				// У штатного конвертера DV позиций меньше, чем у КВ-16А-12,
				// поэтому пересчитываем его диапазон на наши 16.
				return model.NotchFromThrottle(throttleNotchPort.Get() / 8f);
			}
			return 0;
		}

		private static float Read(FastPort port)
		{
			if (port == null)
			{
				return 0f;
			}
			float value = port.Get();
			return value < 0f ? 0f : value;
		}

		// Штатные обороты ТЭД. Именно они, а не расчёт по редуктору,
		// показывают, какой масштаб «обороты на 1 км/ч» получился в игре.
		private float ReadMotorRpm()
		{
			if (tmRpmPort == null)
			{
				tmRpmPort = Find(TmRpmPortIds);
			}
			FastPort port = tmRpmPort;
			return port != null ? port.Get() : 0f;
		}

		private float lastSpeedWarnTime = -100f;
		private float lastTakeOverLogTime = -100f;
		private bool speedPortTakenOver;

		// Отдаём скорость в порты игры, когда штатный фидер молчит.
		//
		// TractionPortsFeeder при неудачной инициализации удаляет себя
		// (TractionPortsFeeder.cs:43-47), и тогда все три порта
		// traction.*_EXT_IN навсегда остаются нулём: в логе 122 раза
		// «порт=0.0 кузов=49.6 км/ч». Игровой спидометр смотрит именно в
		// WHEEL_SPEED_KMH_EXT_IN, поэтому на такой секции он показывал ноль.
		//
		// Пишем все три, как фидер: FORWARD_SPEED_EXT_IN — продольная
		// скорость в м/с, WHEEL_RPM_EXT_IN — обороты колёс, и именно их
		// читают смазочные точки и Lubricator ванильного мода,
		// WHEEL_SPEED_KMH_EXT_IN — километры в час для спидометра.
		private void PublishSpeed(float portKmh, float bodyKmh)
		{
			if (VanillaSpeed.PortLooksAlive(portKmh, bodyKmh))
			{
				if (speedPortTakenOver && Time.time - lastTakeOverLogTime >= 5f)
				{
					lastTakeOverLogTime = Time.time;
					TE3Log.Write("СКОРОСТЬ", "штатный TractionPortsFeeder ожил, "
						+ "порт отдаёт " + portKmh.ToString("F1") + " км/ч — "
						+ "вернули скорость игре");
				}
				speedPortTakenOver = false;
				return;
			}
			if (car == null)
			{
				return;
			}
			// Ссылки закэшированы при резолве; добираем только то, чего
			// тогда не было (семантика прежнего Find на каждый тик).
			if (speedOutPort == null)
			{
				speedOutPort = Find(WheelSpeedPortIds);
			}
			if (fwdOutPort == null)
			{
				fwdOutPort = Find(ForwardSpeedPortIds);
			}
			if (rpmOutPort == null)
			{
				rpmOutPort = Find(WheelRpmPortIds);
			}
			FastPort speedPort = speedOutPort;
			FastPort fwdPort = fwdOutPort;
			FastPort rpmPort = rpmOutPort;
			if (speedPort != null)
			{
				speedPort.Set(speedKmh);
			}
			if (fwdPort != null)
			{
				fwdPort.Set(speedFeeder.ForwardSpeedMs);
			}
			if (rpmPort != null)
			{
				rpmPort.Set(speedFeeder.WheelRpm);
			}

			// Расхождение спидометра и приборов при пробуксовке — не ошибка.
			// Сообщаем один раз, чтобы видеть, буксует ли тепловоз.
			float slip = speedFeeder.Wheelslip;
			if (Time.time - lastSpeedWarnTime >= 5f)
			{
				lastSpeedWarnTime = Time.time;
				TE3Log.Write("СКОРОСТЬ", "спидометр=" + speedKmh.ToString("F1")
					+ " кузов=" + bodyKmh.ToString("F1")
					+ " колёса=" + speedFeeder.WheelRpm.ToString("F0")
					+ " об/мин пробуксовка=" + slip.ToString("F2")
					+ " | порты: " + ProbeSpeedPorts());
			}

			if (!speedPortTakenOver)
			{
				speedPortTakenOver = true;
				lastTakeOverLogTime = Time.time;
				TE3Log.Write("СКОРОСТЬ", "порт WHEEL_SPEED_KMH_EXT_IN не работает "
					+ "(фидер удалился), скорость отдаём в порт сами по формуле "
					+ "игры: кузов=" + bodyKmh.ToString("F1") + " км/ч, R="
					+ speedFeeder.WheelRadiusM.ToString("F2") + " м — спидометр и "
					+ "приборы показывают одно и то же");
			}
		}

		// Кто из портов скорости вообще живой и что в нём лежит. Нужно, чтобы
		// понять, какой именно порт читает спидометр в кабине: он привязан
		// к порту из ccl_bundle, и по коду игры это не определяется.
		private string ProbeSpeedPorts()
		{
			System.Text.StringBuilder sb = new System.Text.StringBuilder();
			for (int i = 0; i < SpeedProbePortIds.Length; i++)
			{
				FastPort p = Find(new[] { SpeedProbePortIds[i] });
				if (p == null)
				{
					continue;
				}
				if (sb.Length > 0)
				{
					sb.Append(", ");
				}
				sb.Append(SpeedProbePortIds[i]);
				sb.Append('=');
				sb.Append(p.Get().ToString("F1"));
			}
			return sb.Length > 0 ? sb.ToString() : "живых портов нет";
		}

		// ---------------- Лог ----------------

		private void LogChanges()
		{
			bool notchChanged = notch != lastNotch;
			bool fieldChanged = fieldMode != lastFieldMode;
			bool fieldWeakNow = Read(fieldWeakTogglePort) >= 0.5f;
			if (fieldWeakNow != lastFieldWeakToggle)
			{
				lastFieldWeakToggle = fieldWeakNow;
				TE3Log.Write("ТЯГА", "управление переходом "
					+ (fieldWeakNow ? "ВКЛЮЧЕНО" : "ВЫКЛЮЧЕНО")
					+ (fieldWeakNow ? "" : " — ступени ослабления поля не работают"));
			}
			if (!fieldChanged && !notchChanged && Time.time - lastLogTime < 1f)
			{
				return;
			}
			lastLogTime = Time.time;
			lastFieldMode = fieldMode;
			float wheelR = Mathf.Max(model.WheelRadiusM, 0.01f);
			TE3Log.WriteFile("ТЯГА", "поз=" + notch + "/" + model.ControllerPositions
				+ " RPM=" + dieselRpm.ToString("F0")
				+ " (нужно " + model.DieselRpmForNotch(notch).ToString("F0") + ")"
				+ " v=" + speedKmh.ToString("F1")
				+ " поле=" + fieldMode + "x" + model.FieldFactor(fieldMode).ToString("F2")
				+ " M=" + (appliedTorqueNm / 1000f).ToString("F1") + " кН·м"
				+ " (цель " + (wheelForceN * model.WheelRadiusM / 1000f).ToString("F1") + ")"
				+ " тики=" + torqueTicks
				+ " F=" + (appliedTorqueNm / wheelR / 1000f).ToString("F1") + " кН"
				+ " U_ТЭД=" + motorVoltsV.ToString("F0") + " В"
				+ " I_ТЭД=" + motorAmpsA.ToString("F0") + " А"
				+ " U_gen=" + genVoltsV.ToString("F0") + " В"
				+ " I_сум=" + genAmpsA.ToString("F0") + " А"
				+ " | ванил: M=" + (Read(vanillaTorquePort) / 1000f).ToString("F1") + " кН·м"
				+ " U=" + Read(vanillaVoltsPort).ToString("F0") + " В"
				+ " I=" + Read(vanillaAmpsPort).ToString("F0") + " А"
				+ " ТЭД=" + Read(workingMotorsPort).ToString("F0")
				+ " переход=" + Read(contactorPort).ToString("F0")
				+ " TMS=" + Read(tmsStatePort).ToString("F0")
				+ " УПер=" + (fieldWeakNow ? 1f : 0f).ToString("F0"));
			LogPassportCheck();
		}

		// Сверка модели с паспортом на каждой позиции контроллера.
		//
		// «Паспорт» здесь — это задание на позицию из данных ТЭ-3: токовый
		// режим держит полный ток ТЭД, тяга идёт из момента M = kФ·Ф·I.
		// Отклонения дают ответ на вопрос, сколько на самом деле отдаёт
		// привод на данной позиции против табличной характеристики. На
		// ослабленном поле тяга и ток законно ниже паспорта полного поля —
		// это цена ступени, и строка это оговаривает.
		private void LogPassportCheck()
		{
			if (model == null)
			{
				return;
			}
			float demand = model.DemandForNotch(notch);
			float pasForceKn = model.ForceAtRatedCurrentN * demand / 1000f;
			float pasAmps = model.MotorRatedCurrentA * demand;
			float pasPowerKw = model.WheelPowerForNotch(notch) / 1000f;
			float pasVolts = engineOn ? pasAmps * model.MotorArmatureResistanceOhm : 0f;

			float wheelR = Mathf.Max(model.WheelRadiusM, 0.01f);
			float actForceKn = appliedTorqueNm / wheelR / 1000f;
			float actPowerKw = appliedTorqueNm * speedKmh / 3.6f / 1000f;

			string name = car != null ? car.gameObject.name : "?";
			TE3Log.WriteFile("ПАСПОРТ", name
				+ " поз=" + notch + "/" + model.ControllerPositions
				+ " v=" + speedKmh.ToString("F1")
				+ " поле=" + fieldMode
				+ " факт: F=" + actForceKn.ToString("F1") + " кН"
				+ " I_ТЭД=" + motorAmpsA.ToString("F0") + " А"
				+ " U_ТЭД=" + motorVoltsV.ToString("F0") + " В"
				+ " P=" + actPowerKw.ToString("F0") + " кВт"
				+ " | паспорт: F=" + pasForceKn.ToString("F1") + " кН"
				+ " I=" + pasAmps.ToString("F0") + " А"
				+ " U_ст=" + pasVolts.ToString("F0") + " В"
				+ " P=" + pasPowerKw.ToString("F0") + " кВт"
				+ " | расх. F=" + PercentOf(actForceKn * 1000f, pasForceKn * 1000f).ToString("F0") + " %"
				+ " I=" + PercentOf(motorAmpsA, pasAmps).ToString("F0") + " %"
				+ " P=" + PercentOf(actPowerKw * 1000f, pasPowerKw * 1000f).ToString("F0") + " %"
				+ (fieldMode != FieldMode.PP
					? " (поле ослаблено до Ф=" + model.FieldFactor(fieldMode).ToString("F2")
						+ ", тяга/ток ниже паспорта полного поля — штатно)" : ""));
		}

		private static float PercentOf(float actual, float passport)
		{
			return passport > 0.001f ? (actual / passport - 1f) * 100f : 0f;
		}

		// Отметки времени разгона от трогания до характерных скоростей.
		// Замер начинается, когда ручка в рабочей позиции и поезд поехал;
		// при сбросе позиции или остановке дизеля счётчик стартует заново.
		private void UpdateAccelerationTimeline()
		{
			bool pulling = engineOn && notch > 0;
			if (!pulling)
			{
				runStartTime = -1f;
				runMilestoneIndex = -1;
				return;
			}
			if (runStartTime < 0f)
			{
				runStartTime = Time.time;
				runMilestoneIndex = -1;
				for (int i = 0; i < RunMilestonesKmh.Length; i++)
				{
					if (speedKmh >= RunMilestonesKmh[i])
					{
						runMilestoneIndex = i;
					}
					else
					{
						break;
					}
				}
			}
			for (int i = runMilestoneIndex + 1; i < RunMilestonesKmh.Length; i++)
			{
				if (speedKmh < RunMilestonesKmh[i])
				{
					break;
				}
				runMilestoneIndex = i;
				float t = Time.time - runStartTime;
				float avgAccel = t > 0.01f ? RunMilestonesKmh[i] / 3.6f / t : 0f;
				string name = car != null ? car.gameObject.name : "?";
				TE3Log.Write("РАЗГОН", name + ": " + RunMilestoneNames[i]
					+ " км/ч за " + t.ToString("F1") + " с от перевода ручки"
					+ " (среднее ускорение " + avgAccel.ToString("F2") + " м/с²,"
					+ " факт v=" + speedKmh.ToString("F1") + " км/ч)");
			}
		}

		// ---------------- Приборы ----------------
		// Крану 395 нужны наши значения: штатная цепь перекрыта, и её
		// напряжение с током описывают силу, которой на колёсах уже нет.
		public float SectionGeneratorVoltageV { get { return genVoltsV; } }
		public float SectionGeneratorCurrentA { get { return genAmpsA; } }
		public float SectionWheelForceN { get { return appliedTorqueNm / Mathf.Max(model.WheelRadiusM, 0.01f); } }
		public float SectionPowerW { get { return appliedTorqueNm * speedKmh / 3.6f; } }
		// Пока своя тяга включена, приборы берут электрику из модели. Выключили —
		// читают то, что показывает игра.
		//
		// Скорости здесь нет намеренно: HUD читает её из порта
		// traction.WHEEL_SPEED_KMH_EXT_IN, как и игровой спидометр, чтобы
		// показания не расходились. Своя тяга в этот порт только пишет.
		public bool OwnTractionActive
		{
			get { return Enabled() && (tickHooked || fallbackTicks > 0); }
		}
		public bool SectionEngineOn { get { return engineOn; } }
		public FieldMode SectionFieldMode { get { return fieldMode; } }
		public int SectionNotch { get { return notch; } }
		public float SectionDieselRpm { get { return dieselRpm; } }
		public int FallbackTicks { get { return fallbackTicks; } }
	}
}
