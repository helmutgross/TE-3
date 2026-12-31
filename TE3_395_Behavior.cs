using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using DV;
using DV.HUD;
using DV.Simulation.Brake;
using DV.Simulation.Cars;
using LocoSim.Implementations;
using DV.ThingTypes;
using DV.Utils;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace TE3Logic
{
	// Кран 395 тепловоза ТЭ-3: своя пневматика вместо игровой BrakeSystem
	// (по образцу крана 394 у М62-130).
	//
	// Положения ручки крана 395 — по устройству крана усл. №394/395
	// (Инструкция по техническому обслуживанию и испытанию тормозного
	// оборудования, п.16.11; Инструкция по эксплуатации тормозов, §10.3):
	//   I   — Зарядка и отпуск: ТМ заряжается широкими каналами от ГР,
	//        УР заряжается до сверхзарядного давления.
	//   II  — Поездное: поддержание зарядного давления ТМ (стабилизатор
	//        гасит сверхзарядку), УР на норме.
	//   III — Перекрыша БЕЗ питания ТМ: утечки не восполняются (истощимое).
	//   IV  — Перекрыша С питанием ТМ: утечки ТМ восполняются из ГР до
	//        уровня УР, УР держится практически постоянно.
	//   VA  — Служебное торможение медленным темпом (канал Ø0,75 мм):
	//        0,5 кгс/см² за 15–20 с (≈0,03 кгс/см²/с), длинносоставные.
	//   V   — Служебное торможение (канал Ø2,3 мм): 1 кгс/см² за 4–6 с
	//        (≈0,2 кгс/см²/с). ТМ следует за УР.
	//   VI  — Экстренное торможение: ТМ 5→1 кгс/см² не более 3 с
	//        (≈1,33 кгс/см²/с), УР 5→1 не более 15 с (≈0,27 кгс/см²/с).
	// Порядок щелчков в префабе ТЭ-3 (C_TrainBrake, 7 щелчков,
	// шаг = индекс/6): I, II, III, IV, V, VA, VI (state 4 = V, state 5 = VA).
	// ТО — порядок сектора крана 394-002 по инструкции — там VA идёт перед V;
	// в префабе наоборот, поэтому мапинг по практике (замеры темпов в игре).
	//
	// Стрелки в префабе ТЭ-3:
	//   TM   — тормозная магистраль (шкала 0–6, норма 5.0–5.2)
	//   Grez — главный резервуар (норма 7.5–8.3)
	//   TC   — тормозные цилиндры (полное служебное 3.8–4.0)
	//   UR   — уравнительный резервуар (= ТМ в поездном и перекрыше)
	public class TE3_395_Behavior : MonoBehaviour
	{
		// Количество положений ручки крана 395 = числу notches у C_TrainBrake.
		private const int STATE_COUNT = 7;
		private const float TRAIN_BRAKE_SCALE = 6f; // STATE_COUNT - 1

		// Ручка 254 (независимый тормоз) на ТЭ-3 — 5 положений.
		private const int LOCO_BRAKE_NOTCHES = 5;
		private const float LOCO_BRAKE_SCALE = 4f; // LOCO_BRAKE_NOTCHES - 1

		private const float NOMINAL_PIPE = TE3BrakeWave.NominalGaugePressure;
		private const float ER_FILL_RELEASE = 0.5f;
		private const float ER_FILL_RUNNING = 0.15f;
		private const float PIPE_FILL_RELEASE = 0.8f;
		private const float DEFAULT_MAX_CYLINDER = 4f;

		// Темпы по инструкции РЖД (краны 394/395, испытания §16.11):
		// служебное V — 1 кгс/см² за 4–6 с; VA — 0,5 кгс/см² за 15–20 с;
		// экстренное VI — ТМ 5→1 за 3 с, УР 5→1 за 15 с.
		private const float ER_DRAIN_SERVICE = 0.2f;      // V: канал Ø2,3 мм
		private const float ER_DRAIN_SERVICE_SLOW = 0.03f; // VA: канал Ø0,75 мм (0.5/17.5)
		private const float ER_DRAIN_EMERGENCY = 0.27f;   // VI: УР 5→1 за 15 с
		private const float PIPE_DROP_EMERGENCY = 1.33f;   // VI: ТМ 5→1 за 3 с
		private const float IV_LEAK_FEED_RATE = 0.15f;     // IV: питание утечек ТМ из ГР
		private float nextLapTrace;
		private int lastLapTracePosition = -1;

		// Источники звука кабины висят на корне кузова. У ТЭ-3 кабина далеко от
		// корня, поэтому радиус должен быть заметно больше, чем 1..3 м у М62,
		// иначе звук полностью гаснет по стандартному rolloff-кривому Unity.
		private const float CAB_MIN_DISTANCE = 5f;
		private const float CAB_MAX_DISTANCE = 60f;

		// Уставка громкости компрессора. Было 0,7 — оказалось громко на
		// фоне остального, убавили на 40%: 0,7 * 0,6 = 0,42.
		// Реальная громкость ещё домножается на загрузку по давлению
		// в ПМ и на множитель гейта запуска.
		private const float CompressorVolume = 0.42f;

		// Компрессор подчиняется тому же гейту запуска, что и слои
		// de.RPM_NORMALIZED, и берёт у него множитель Gain. Отсчёт от
		// одной и той же кнопки пуска и до одной и той же отметки 11,20 с,
		// иначе компрессор и звук работы разъедутся по времени.
		//
		// Исходная формула громкости, если понадобится вернуть всё как
		// было без гейта: CompressorVolume(0.42) * Лерп(1.0; 0.6 по ПМ
		// 4..8.5 бар) * soundVolume, подъём и спуск по 3.0/с.
		private static bool compressorOriginalLogged;
		private bool wasCompressorRunning;
		private TE3EngineSoundGate engineGate;

		// ------------------------------------------------------------------
		// Компрессор КТ-6 и главный резервуар
		//
		// Регулятор давления сбрасывает компрессор в холостой режим, а не
		// выключает его, поэтому порога два: ниже нижнего компрессор берёт
		// нагрузку, выше верхнего сбрасывается и почти не качает.
		private const float CompressorLoadBar = 7.6f;
		private const float CompressorUnloadBar = 8.3f;

		// Скорость накачки. КТ-6 выдаёт около 5,5 м3/мин свободного воздуха,
		// ГР секции — 2000 л (compressor.MAIN_RES_VOLUME). По закону Бойля-
		// Мариотта наполнение 2000 л с 1 до 8,5 бар занимает около 2,5-3 минут,
		// то есть средняя скорость 0,05-0,09 бар/с. Ниже — холостые обороты,
		// выше — номинальные.
		private const float CompressorChargeBarPerSecIdle = 0.05f;
		private const float CompressorChargeBarPerSecMax = 0.10f;
		// Холостой ход компрессора всё же немного подъедает воздух.
		private const float CompressorIdleLeakBarPerSec = 0.004f;

		// Имена портов: у ТЭ-3 ручка поездного тормоза ведёт на ConfigurablePort
		// с ID "brake" (brake.EXT_IN), у М62-130 — на порт "TrainBrake".
		// Поддерживаем оба варианта.
		private static readonly string[] TrainBrakePortIds = { "brake.EXT_IN", "TrainBrake.EXT_IN" };
		private static readonly string[] LocoBrakePortIds = { "indBrake.EXT_IN" };
		private static readonly string[] CutoutPortIds = { "brakeCutout.EXT_IN" };
		private static readonly string[] HornPortIds = { "hornControl.EXT_IN", "hornControl.CONTROL" };

		// Продувка (сброс ГР в атмосферу). На М62 это produv1..4, на ТЭ-3 таких
		// портов нет — ветка просто ничего не делает.
		private static readonly string[] BlowdownPortIds = { "produv1.EXT_IN", "produv2.EXT_IN", "produv3.EXT_IN", "produv4.EXT_IN" };

		private TrainCar car;
		private BrakeSystem bs;

		private bool isInitialized;
		private bool valveEnabled = true;
		private bool soundsEnabled = true;
		private float maxCylinderPressure = DEFAULT_MAX_CYLINDER;
		private float soundVolume = 1f;

		// Стрелки в кабине ТЭ-3 (KABINA) сами едут от своих портов:
		//   TM   — тормозная магистраль
		//   Grez — главный резервуар
		//   TC   — тормозные цилиндры
		//   UR   — уравнительный резервуар
		private static readonly string[] GrezPortIds = { "Grez.EXT_IN", "Grez" };
		private static readonly string[] UrPortIds = { "UR.EXT_IN", "UR" };
		private static readonly string[] TmPortIds = { "TM.EXT_IN", "TM" };
		private static readonly string[] TcPortIds = { "TC.EXT_IN", "TC" };

		// Разобщительные краны на двух трубах, подходящих к крану 254.
		// Это не дубли рукоятки 254: пока оба крана перекрыты, перевод
		// локомотивного тормоза не даёт ничего. 0 — перекрыто, 1 — открыто.
		// Ручка 254 сама по себе в C_LocoBrake → indBrake.EXT_IN.
		private static readonly string[] Cock254OnePortIds = { "254_1.EXT_IN", "254_1" };
		private static readonly string[] Cock254TwoPortIds = { "254_2.EXT_IN", "254_2" };

		// Тяговая электрика: напряжение генератора, его ток, ток заряда
		// батареи и напряжение цепей управления.
		private static readonly string[] GenVoltagePortIds = { "napr_gen.EXT_IN", "napr_gen" };
		private static readonly string[] GenCurrentPortIds = { "tok_gen.EXT_IN", "tok_gen" };
		private static readonly string[] BatCurrentPortIds = { "tok_bat.EXT_IN", "tok_bat" };
		private static readonly string[] CtrlVoltagePortIds = { "napr_upr.EXT_IN", "napr_upr" };

		// Тепловой и смазочный режим дизеля 10Д-100: температуры воды и масла,
		// давления масла, топлива и воздух пневмоконтакторов. Вторую секцию
		// (TempWater_2 / Oil_Pressure_2) пока не выводим — порты ищутся только
		// для отчёта в логе, значения в них не пишутся.
		private static readonly string[] TempWater1PortIds = { "TempWater_1.EXT_IN", "TempWater_1" };
		private static readonly string[] TempWater2PortIds = { "TempWater_2.EXT_IN", "TempWater_2" };
		private static readonly string[] OilPressure1PortIds = { "Oil_Pressure_1.EXT_IN", "Oil_Pressure_1" };
		private static readonly string[] OilPressure2PortIds = { "Oil_Pressure_2.EXT_IN", "Oil_Pressure_2" };
		private static readonly string[] OilTempPortIds = { "Oil_Temp.EXT_IN", "Oil_Temp" };
		private static readonly string[] FuelPressurePortIds = { "Fuel_Pressure.EXT_IN", "Fuel_Pressure" };
		private static readonly string[] ContactorAirPortIds = { "Vozduh_Kontaktor.EXT_IN", "Vozduh_Kontaktor" };

		// Охлаждение: жалюзи и муфта вентилятора. Это входы состояния, а не
		// приборы: тепловая модель читает их каждый кадр и точно так же
		// реагирует, когда порт записала автоматика (AvtomatReg), и когда —
		// ручной тумблер кабины. Ручной режим охлаждает ничем не хуже авто.
		private static readonly string[] ZhVerhPortIds = { "ZhVerh.EXT_IN", "ZhVerh" };
		private static readonly string[] ZhLeftPortIds = { "ZhLeft.EXT_IN", "ZhLeft" };
		private static readonly string[] ZhRightPortIds = { "ZhRight.EXT_IN", "ZhRight" };
		private static readonly string[] MuftaVentPortIds = { "MuftaVent.EXT_IN", "MuftaVent" };

		// ------------------------------------------------------------------
		// Цепочка разрешений на включение
		//
		// Порядок включения на реальном тепловозе и в кабине ТЭ-3 такой:
		//   1. ванильные предохранители — живут сами, мы их не ловим, всё
		//      ниже предохранителей уже мертво вместе с ними;
		//   2. Upravlenie_Obshee    — общее управление, главный тумблер. Без
		//      него с кнопок не включается НИЧЕГО, включая сами разрешения;
		//   3. Upravlenie_Mashinami — управление машинами. Даёт пуск дизеля
		//      и топливный насос, но тоже только при общем управлении;
		//   4. Manometry_ON         — питание приборов. Гасит все манометры,
		//      кроме УР: УР на боевом тепловозе пневматический и живёт
		//      всегда, остальные приборы электромеханические.
		// Уровни не равнозначны: общее управление — родитель всего, а
		// управление машинами разрешает только пуск и насос, приборы от него
		// не зависят.
		private static readonly string[] ObsheeControlPortIds = { "Upravlenie_Obshee.EXT_IN", "Upravlenie_Obshee" };
		private static readonly string[] MashinamiControlPortIds = { "Upravlenie_Mashinami.EXT_IN", "Upravlenie_Mashinami" };
		private static readonly string[] ManometryOnPortIds = { "Manometry_ON.EXT_IN", "Manometry_ON" };

		// Топливный насос. В ванильной системе ДВ такой порт отсутствует,
		// поэтому fuel_pump1 — висячий ExternalControlDefinition: его читает
		// только наша модель, и он поднимает давление топлива до нормы перед
		// пуском. Пуск дизеля — ванильный de.IGNITION_EXT_IN.
		private static readonly string[] FuelPump1PortIds = { "fuel_pump1.EXT_IN", "fuel_pump1" };
		private static readonly string[] IgnitionPortIds = { "de.IGNITION_EXT_IN", "de.IGNITION" };

		// Кнопка «пуск 2 секции» в кабине. На префабе есть control
		// C_Start_2section, он и пишет в этот порт. Это команда от ведущей
		// кабины, а не лампа, поэтому порт только читается и никогда не
		// пишется модом.
		private static readonly string[] Start2SectionPortIds =
			{ "Start_2section.EXT_IN", "Start_2section" };

		// Ванильный предохранитель пускателя секции. На секции Б это единственный
		// орган, который машинист трогает в её кабине: включил «только fuse» —
		// и секция готова к пуску из кабины А.
		private const string StarterFuseId = "fusebox.ENGINE_STARTER";

		// Перекрытие подачи топлива. Порт читает штатный StarterControl с
		// типом FuelCutoff, то есть это настоящий топливный клапан: при 1
		// дизель глохнет независимо от того, кто его крутил.
		private static readonly string[] EmergencyEngineOffPortIds =
			{ "de.EMERGENCY_ENGINE_OFF_EXT_IN", "de.EMERGENCY_ENGINE_OFF" };

		// Тумблер «топливный насос 2» в кабине ведущей секции. На префабе он
		// есть (control C_Oil_pump2) и пишет в этот порт, поэтому порт
		// только читается — как и Start_2section. Раньше мод писал сюда
		// состояние соседнего насоса, из-за чего тумблер не работал: мод
		// затирал значение ручки каждый кадр.
		private static readonly string[] FuelPump2PortIds = { "fuel_pump2.EXT_IN", "fuel_pump2" };

		// Порты самого симулятора: по ним берём обороты дизеля, скорость,
		// положение контроллера и параметры машины.
		private static readonly string[] EngineRpmPortIds = { "de.RPM", "de.RPM_NORMALIZED" };
		private static readonly string[] EngineOnPortIds = { "de.ENGINE_ON" };
		private static readonly string[] IdleRpmNormPortIds = { "de.IDLE_RPM_NORMALIZED" };
		private static readonly string[] MaxRpmPortIds = { "de.MAX_RPM" };
		private static readonly string[] WheelSpeedPortIds = { "traction.WHEEL_SPEED_KMH_EXT_IN" };
		private static readonly string[] ThrottleNotchPortIds = { "throttlePower.NOTCH", "throttle.EXT_IN" };
		private static readonly string[] GearRatioPortIds = { "transmission.GEAR_RATIO" };
		private static readonly string[] TmMaxAmpsPortIds = { "tm.MAX_AMPS_PER_TM" };
		// Порты только для чтения: по ним снимаем реальную характеристику
		// штатной цепи при калибровке. Ничего в них не пишем.
		private static readonly string[] GenVoltageReadPortIds = { "tractionGenerator.VOLTAGE" };
		private static readonly string[] GenPowerOutPortIds = { "tractionGenerator.POWER_OUT" };
		private static readonly string[] TransmissionTorquePortIds = { "transmission.TORQUE_OUT" };
		private static readonly string[] TmResistancePortIds = { "tm.SINGLE_MOTOR_EFFECTIVE_RESISTANCE" };
		private static readonly string[] TmRpmPortIds = { "tmRpmCalculator.TM_RPM" };
		private static readonly string[] TmMaxRpmPortIds = { "tm.RPM_NORMALIZED" };
		private static readonly string[] GenThrottlePortIds = { "tractionGenerator.THROTTLE" };
		private static readonly string[] GenLoadTorquePortIds = { "tractionGenerator.LOAD_TORQUE" };
private static readonly string[] TmAmpsPerTmPortIds = { "tm.AMPS_PER_TM" };
	private static readonly string[] TmVoltsPortIds = { "tm.MOTOR_VOLTS" };
	private static readonly string[] TmFieldFluxPortIds = { "tm.FIELD_FLUX" };
	// Полный набор портов для анализатора [SIM] — только чтение. Это весь
	// тракт тяги: генератор, тяговый мотор-комплект, редуктор, колёса и
	// дизель. По этим портам снимаем факт того, что посчитал штатный sim,
	// и сравниваем его с целевой характеристикой из CCL. Так можно точно
	// регулировать ток, напряжение, ослабление поля и передачи, ничего не
	// меняя в самом CCL: крутим значение в редакторе, смотрим [SIM].
	private static readonly string[] GenExcitationPortIds = { "tractionGenerator.EXCITATION" };
	private static readonly string[] GenPowerInPortIds = { "tractionGenerator.POWER_IN" };
	private static readonly string[] GenGoalPowerPortIds = { "throttlePower.GOAL_POWER" };
	private static readonly string[] GenGoalRpmNormPortIds = { "throttlePower.GOAL_RPM_NORMALIZED" };
	private static readonly string[] GenDynBrakePortIds = { "tractionGenerator.DYNAMIC_BRAKE" };
	private static readonly string[] TmEffectiveResPortIds = { "tm.EFFECTIVE_RESISTANCE" };
	private static readonly string[] TmTorqueOutPortIds = { "tm.TORQUE_OUT" };
	private static readonly string[] TmActiveConfigPortIds = { "tm.ACTIVE_CONFIGURATION" };
	private static readonly string[] TmPendingConfigPortIds = { "tm.PENDING_CONFIGURATION" };
	private static readonly string[] TmWorkingMotorsPortIds = { "tm.WORKING_TRACTION_MOTORS" };
	private static readonly string[] TmCurrentLimitPortIds = { "tm.CURRENT_LIMIT_REQUEST" };
	private static readonly string[] TmPowerInPortIds = { "tm.POWER_IN" };
	private static readonly string[] TmPowerOutPortIds = { "tm.POWER_OUT" };
	private static readonly string[] TmContactorPortIds = { "tm.CONTACTOR_CHANGE" };
	private static readonly string[] TmDynBrakePortIds = { "tm.DYNAMIC_BRAKE_ACTIVE" };
	private static readonly string[] TmTmsStatePortIds = { "tm.TMS_STATE" };
	private static readonly string[] TransmissionTorqueInPortIds = { "transmission.TORQUE_IN" };
	private static readonly string[] TransmissionGearPortIds = { "transmission.GEAR_RATIO" };
	private static readonly string[] TractionTorquePortIds = { "traction.TORQUE_IN" };
	private static readonly string[] TractionWheelRpmPortIds = { "traction.WHEEL_RPM_EXT_IN" };
	private static readonly string[] DeThrottlePortIds = { "de.THROTTLE" };
	private static readonly string[] DeLoadTorquePortIds = { "loadTorqueCalculator.LOAD_TORQUE_TOTAL" };
	private static readonly string[] DeRpmNormPortIds = { "de.RPM_NORMALIZED" };
	private static readonly string[] DeMaxPowerPortIds = { "de.MAX_POWER" };
	private static readonly string[] SlugsTotalAmpsPortIds = { "slugsPowerCalculator.TOTAL_AMPS" };
	private static readonly string[] SlugsEffResPortIds = { "slugsPowerCalculator.EFFECTIVE_RESISTANCE" };
	private static readonly string[] SlugsExtAmpsPortIds = { "slugsPowerCalculator.EXTERNAL_AMPS_EXT_IN" };
		private static readonly string[] SlugsExtResPortIds = { "slugsPowerCalculator.EXTERNAL_EFFECTIVE_RESISTANCE_EXT_IN" };
		private static readonly string[] ReverserPortIds = { "reverser.REVERSER" };
		// Прямые порты контроллера и реверсора, как их читает TractionOverride,
		// — по ним ведущая кабина командует симуляцией ведомой секции.
		private static readonly string[] DriverThrottlePortIds = { "throttle.EXT_IN" };
		private static readonly string[] DriverReverserPortIds =
			{ "reverser.Control_EXT_IN", "ext_reverser.EXT_IN", "reverser.EXT_IN" };
		private static readonly string[] GenFuseOffPortIds = { "tractionGenerator.OVERCURRENT_POWER_FUSE_OFF" };
		private static readonly string[] GenExtLimitPortIds = { "tractionGenerator.EXTERNAL_CURRENT_LIMIT_ACTIVE" };
		private static readonly string[] TmFuseOffPortIds = { "tm.OVERHEAT_POWER_FUSE_OFF" };
		private static readonly string[] CombineCockPortIds = { "Combine367.EXT_IN" };
	// Настоящий суммарный ток тяговых двигателей и настоящая мощность
	// генератора. По замеру от 15:03 модельный ток расходился с игрой
	// втрое (2018 А против 1119 А), потому что считался от datasheet, а
	// штатная цепь sim считает ток по-своему и почти не реагирует на
	// дроссель: держит ~1100-1150 А от поз 4 до поз 15. Приборы
	// показывают то, что реально происходит в игре, поэтому берём
	// штатные значения, а модель оставляем запасным вариантом.
	private static readonly string[] TmTotalAmpsPortIds = { "tm.TOTAL_AMPS" };

	// Уровни песка, топлива и масла для HUD. Штатные, читаем только.
	private static readonly string[] SandLevelPortIds = { "sand.NORMALIZED" };
	private static readonly string[] FuelLevelPortIds = { "fuel.NORMALIZED" };
	private static readonly string[] OilLevelPortIds = { "oil.NORMALIZED" };


		private readonly Dictionary<string, FastPort> fPorts = new Dictionary<string, FastPort>(StringComparer.OrdinalIgnoreCase);

		private string trainBrakePortId;
		private string locoBrakePortId;
		private string cock254OnePortId;
		private string cock254TwoPortId;
		private string cutoutPortId;
		private string hornPortId;
		private string grezPortId;
		private string urPortId;
		private string tmPortId;
		private string tcPortId;
		private string genVoltagePortId;
		private string genCurrentPortId;
		private string batCurrentPortId;
		private string ctrlVoltagePortId;

		// Тепловой режим дизеля. Модель живёт отдельно от поведения крана 395,
		// её публичный API — только пять приборных величин в порты.
		private string tempWater1PortId;
		private string oilPressure1PortId;
		private string oilTempPortId;
		private string fuelPressurePortId;
		private string contactorAirPortId;

		// Состояние охлаждения (жалюзи/муфта) для тепловой модели.
		private string zhVerhPortId;
		private string zhLeftPortId;
		private string zhRightPortId;
		private string muftaPortId;

		// Приборы второй секции. На настоящем ТЭ-3 кабина одна на секцию,
		// но пульт показывает обе: «Масло секции 1», «Вода секции 2» и т.д.
		// Значения в эти порты идут от соседней секции, то есть от её
		// собственного крана 395 и её тепловой модели. Пока секция одна,
		// порты молчат: показывать заведомо чужие цифры хуже, чем ничего.
		private string tempWater2PortId;
		private string oilPressure2PortId;

		// Команды второй секции. Живут на вагоне ведущей кабины, поэтому
		// читаются с чужого вагона через partner/leader, а не со своего.
		private string start2SectionPortId;
		private string fuelPump2PortId;

		// Состояние ванильного пускателя: кэшируем, опрос по событию.
		private bool starterFuseOn;
		private bool starterFuseKnown;
		private Fuse starterFuse;
		private bool starterFuseHooked;
		private bool starterFuseLastState;
		private float lastStarterFuseLogTime = -100f;
		private bool starterFuseWarned;

		private readonly DieselThermalModel thermal = new DieselThermalModel();
		private readonly Te3CoolingAuto cooling = new Te3CoolingAuto();
		private byte? networkCooling;
		private float networkWaterC;
		private float networkOilC;

		// Разрешения на включение и порт, которым они управляют.
		private string obsheePortId;
		private string mashinamiPortId;
		private string manometryOnPortId;
		private string fuelPump1PortId;
		private string ignitionPortId;
		private string emergencyEngineOffPortId;
		private string reverserPortId;
		private string genFuseOffPortId;
		private string genExtLimitPortId;
		private string tmFuseOffPortId;
		private string combineCockPortId;
		private int lastCombineCockPos = -1;
		private bool combineCockCaptured;
		private float combineCockSpawnRaw;
		private bool combineCockMoved;
		private bool lastCombineCockMovedLogged;
		private float lastPneuLogTime;
		private bool overchargeProbeActive;
		private int overchargeProbePosition = -1;
		private float overchargeProbeTransitionTime;
		private float nextOverchargeProbeTime;
		private float nextMpGaugeLogTime;
		private float nextMpBrakeProfileTime;
		private int lastMpGaugePosition = -1;
		// Ставили ли мы сами перекрытие подачи. Помним, чтобы не отпускать
		// аварийное выключение, которое машинист вытянул сам.
		private bool fuelCutoffApplied;

		// Холодный дизель не тянет нагрузку: пока вода холоднее ColdStallTempC,
		// резкий набор позиций контроллера глушит его так же, как перекрытие
		// топлива. Триггер — скорость набора, а не сама позиция: медленно
		// поднимать можно, рвать с места на холодную — нельзя.
		private const float ColdStallTempC = 40f;
		private const float ColdStallLoadRise = 0.3f;  // доля мощности (0..1)
		private const float ColdStallWindow = 2f;      // с
		private bool coldStallActive;
		private bool coldStallStarterReleased;
		private float coldStallRise;
		private float coldStallLastLoad;

		private float lastTractionLogTime;
		private float lastElecLogTime;
		private float engineOnTime = -1f;
		private FieldMode fieldMode = FieldMode.PP;
		private readonly TractionModel traction = new TractionModel();

		// Паспортный патч префаба (CclPassportPatch): ставится из FixedUpdate
		// с ретраями, пока sim не поднимется. Работает при любом OwnTraction.
		private bool cclPatchDone;
		private float cclPatchNextTry;

		// Собственная тяга секции. Компонент один на вагон, и кран 395 берёт
		// у него только приборные величины: считать момент и перекрывать
		// штатную цепь крану не нужно.
		private TractionOverride ownTraction;

		// Обороты дизеля. Скорость идёт из traction.WHEEL_SPEED_KMH_EXT_IN,
		// куда её кладёт TractionPortsFeeder по вращению колёс: считать её
		// самому по смещению кузова нельзя — игра сдвигает начало координат.
		private string engineRpmPortId;
		private string engineOnPortId;
		private string wheelSpeedPortId;
		private string throttleNotchPortId;
		// Порты, по которым ведущая кабина командует ведомой секцией. Совпадают
		// с теми, что читает TractionOverride, — тянем и направление.
		private string throttleDrvPortId;
		private string reverserDrvPortId;
		// Диагностика дросселя: логируем изменение порта throttle.EXT_IN,
		// чтобы видеть, кто его обнуляет (ЭПК, ЭПЛ, санкция, MU).
		private float lastThrottleLogged = float.NaN;
		// Память ручки контроллера ведомой секции: пока она ведомая, порт
		// несёт команду ведущей (для тяги), а ручка стоит на сохранённой
		// позиции машиниста. При возврате в кабину порт восстанавливаем.
		private readonly Te3CabSimulationInputs cabSimulationInputs = new Te3CabSimulationInputs();
		private float? remoteReverser;
		private float? remoteThrottle;
		// Реверсор переживает перезагрузку кабины: интерьер выгружается при
		// выходе и собирается заново при входе, и рычаг вернулся бы в
		// нейтраль. Запоминаем положение и возвращаем его после загрузки.
		private float reverserMemory = 0.5f;
		private bool reverserMemoryKnown;
		private float reverserRestoreUntil;
		private bool reverserRestorePending;
		private const float ReverserRestoreWindowS = 10f;
		private string genVoltageReadPortId;
		private string genPowerOutPortId;
		private string tmAmpsPerTmPortId;
		private string tmVoltsPortId;
		private string tmFieldFluxPortId;
		private string tmTotalAmpsPortId;
		private string transmissionTorquePortId;
		private string tmResistancePortId;
		private string tmRpmPortId;
		private string tmRpmNormalizedPortId;
		private string sandPortId;
		private string fuelPortId;
		private string oilPortId;
private string genThrottlePortId;
	private string genLoadTorquePortId;
	private string genExcitationPortId;
	private string genPowerInPortId;
	private string genGoalPowerPortId;
	private string genGoalRpmNormPortId;
	private string genDynBrakePortId;
	private string tmEffectiveResPortId;
	private string tmTorqueOutPortId;
	private string tmActiveConfigPortId;
	private string tmPendingConfigPortId;
	private string tmWorkingMotorsPortId;
	private string tmCurrentLimitPortId;
	private string tmPowerInPortId;
	private string tmPowerOutPortId;
	private string tmContactorPortId;
	private string tmDynBrakePortId;
	private string tmTmsStatePortId;
	private string transmissionTorqueInPortId;
	private string transmissionGearPortId;
	private string tractionTorquePortId;
	private string tractionWheelRpmPortId;
	private string deThrottlePortId;
	private string deLoadTorquePortId;
	private string deRpmNormPortId;
	private string deMaxPowerPortId;
	private string slugsTotalAmpsPortId;
	private string slugsEffResPortId;
	private string slugsExtAmpsPortId;
	private string slugsExtResPortId;
		private bool simCalibrated;

		// Ток, который мы разрешаем локомотиву. Сглаживаем сами, чтобы
		// ограничитель не дёргал момент при ступенях поля.
		// Начинаем с нуля, а не с бесконечности: SmoothDamp от бесконечности
		// никогда не сходится к цели, и ограничитель остался бы выключенным.
		// Положение крана и предыдущее (для щелчков/свиста).
		private int state = 1;
		private int lastState = 1;
		private int lastIndState;

		// Давления в «своих» переменных, которые потом скармливаются BrakeSystem.
		private float virtualER = NOMINAL_PIPE; // уравнительный резервуар
		private float visualTM = NOMINAL_PIPE;  // тормозная магистраль
		private float visualTC_Loco;            // тормозные цилиндры локомотива

		private float tcRate;
		private float smoothTcRate;

		// Что в последний раз ушло на стрелки напряжения и тока генератора.
		// HUD читает отсюда, чтобы экран и кабина показывали одно и то же.
		private float lastGaugeVoltage;
		private float lastGaugeAmps;

		// Мощность, которую в данный момент отдаёт генератор этой секции.
		private float lastSectionPowerW;

		// Сглаживание приборов. Ступень поля переключается мгновенно, а ток
		// при этом меняется с 1511 А на 2458 А — на стрелке это выглядит
		// ударом. Саму физику не трогаем: фильтруем только то, что уходит на
		// индикаторы.
		private float shownVoltage;
		private float shownAmps;
		private float shownPowerW;
		private float shownRpm;
		private bool shownValid;
		// Сглаженное напряжение цепей управления. Поднимается плавно после
		// включения общего управления, а не скачком на рабочее значение.
		private float ctrlVoltageSmooth;

		// Плавное «оживание» приборов после подачи питания (Manometry_ON).
		// Пока тумблер питания приборов выключен, ramp=0 и все стрелки,
		// зависящие от него, стоят в нуле. После включения ramp едет к 1
		// примерно за 1-2 секунды, и стрелки набегают на рабочее показание.
		private float manometryRamp;

		private const float GaugeTau = 0.35f;
		private const float CtrlVoltageTau = 1.0f;
		private const float ManometryRiseTau = 0.5f;

		private static float LowPass(float shown, float target, float tau, float dt)
		{
			if (tau <= 0.0001f)
			{
				return target;
			}
			// Экспоненциальное сглаживание, независимое от шага FixedUpdate.
			float k = 1f - Mathf.Exp(-dt / tau);
			return shown + (target - shown) * k;
		}
		private float lastPowerLogTime;
		private bool isCompressorRunning;

		// Ручка 254 в отпущенном положении.
		public bool IndBrakeReleased;

		// Состояние СМЕ (один кран открыт, остальные в 6-м положении).
		public bool IsSmeConsist;
		public bool IsSmeFollower;
		public bool IsSmeSchemeAssembled;

		// Ведущая секция А. На двухсекционном ТЭ-3 одна секция ведёт, вторая
		// заводится из кабины ведущей. Пока секция одна, она ведущая.
		private bool isLeadingSection = true;
		private bool isLeaderKnown;

		// Кем поезд был ведущим до текущего кадра. Память общая на весь поезд
		// и лежит по trainset, а не внутри компонента.
		//
		// Раньше она была своя у каждого вагона, и это кончилось падением
		// игры. Секции выполняют FixedUpdate по очереди, и в кадре смены
		// кабины первая вагон уже переписал своё решение на новую ведущую,
		// а вторая ещё хранит старое. Обе указывают друг на друга, и цепочка
		// разрешений уходит в бесконечную рекурсию: процесс падает с
		// 0xC0000005 в ntdll.dll. Общий слот по trainset убирает саму
		// возможность разойтись, потому что все вагоны читают и пишут одно
		// и то же значение независимо от порядка вызовов.
		private static readonly Dictionary<int, TE3_395_Behavior> lastLeaderByTrainset =
			new Dictionary<int, TE3_395_Behavior>();
		private static int leaderSlotPruneCounter;

		// Ключ поезда. Trainset не наследует UnityEngine.Object и своего
		// GetInstanceID не имеет, поэтому берём первый вагон состава: пока
		// поезд существует, этот вагон на месте. Если первым вагоном вдруг
		// окажется другой тепловоз, слот просто не найдётся и сработает
		// безопасный откат.
		private static int ControlGroupKey(List<TrainCar> group)
		{
			int key = int.MaxValue;
			foreach (TrainCar section in group)
				key = Math.Min(key, section.GetInstanceID());
			return key;
		}

		// Кто был ведущим у этого поезда. Значение проверяется на
		// принадлежность поезду: если слот достался от другого тепловоза или
		// от удалённого вагона, оно не годится и игнорируется.
		private static TE3_395_Behavior RememberedLeader(List<TrainCar> group)
		{
			int key = ControlGroupKey(group);
			TE3_395_Behavior remembered;
			if (!lastLeaderByTrainset.TryGetValue(key, out remembered) || remembered == null)
			{
				return null;
			}
			if (remembered.car == null || !group.Contains(remembered.car))
			{
				return null;
			}
			return remembered;
		}

		private static void RememberLeader(List<TrainCar> group, TE3_395_Behavior leader)
		{
			int key = ControlGroupKey(group);
			lastLeaderByTrainset[key] = leader;
			// Поездов в мире немного, но слот переживает пересборку мира.
			// Раз в сто писем чистим уничтоженные вагоны, иначе словарь
			// растёт и держит ссылки на мёртвые объекты.
			if (++leaderSlotPruneCounter >= 100)
			{
				leaderSlotPruneCounter = 0;
				PruneLeaderSlots();
			}
		}

		private static void PruneLeaderSlots()
		{
			List<int> dead = null;
			foreach (KeyValuePair<int, TE3_395_Behavior> pair in lastLeaderByTrainset)
			{
				if (pair.Value == null || pair.Value.car == null)
				{
					if (dead == null)
					{
						dead = new List<int>();
					}
					dead.Add(pair.Key);
				}
			}
			if (dead == null)
			{
				return;
			}
			for (int i = 0; i < dead.Count; i++)
			{
				lastLeaderByTrainset.Remove(dead[i]);
			}
		}

		private TE3_395_Behavior lastLeader;

		// Секция, из кабины которой пришли команды на запуск этой. Запоминается
		// в тот самый кадр, когда дизель пошёл, и держится, пока он работает.
		//
		// Без этого смена кабины глушила обе секции. Стоило войти в соседнюю
		// кабину, как рабочей становилась она, а в ней все тумблеры в нуле:
		// машинист туда ещё ничего не переключал. Обе секции начинали читать
		// пустую кабину, цепочка разрешений давала отказ, и ApplyFuelCutoff
		// перекрывал подачу топлива уже работающим дизелям. По логу это
		// выглядело как мгновенная смерть обеих секций в момент вставки 367.
		//
		// Смысл записи такой: команды на пуск шли из конкретной кабины, и
		// пока дизель работает, он остаётся под тем же управлением. Чтобы
		// перевести работающую секцию под управление другой кабины, её надо
		// заглушить и пустить заново — как на настоящем тепловозе.
		private TE3_395_Behavior commandSource;
		private bool wasEngineOn;
		private bool relayedStarter;

		// HUD. Feeder создаётся вместе с инициализацией, а подписывается на
		// LocoHUDProvider только когда игрок сидит именно в этом тепловозе:
		// у каждой секции свой feeder, и на экране должен быть тот, в кабине
		// которого машинист находится сейчас.
		private TE3HudFeeder hudFeeder;
		private bool hudHandlerAttached;
		private float nextHudCheckTime;

		public int CurrentState { get { return state; } }

		// Открыта ли блокировка 367 в кабине этой секции: ручка вставлена и
		// повёрнута. Роли тяги используют положение блокировки отдельно
		// от положения комбинированного крана.
		public bool CutoutOpen { get { return bs != null && Te3Net.LocomotiveHasOwner(car) && GetVal(cutoutPortId) > 0.5f; } }

		// Разрядка магистрали от ЭПК (срыв): ставит AlsnSystem, читает
		// пневматика. Ручка крана при этом НЕ двигается — ЭПК разряжает
		// магистраль своим клапаном, как настоящий ЭПК-150. Восстановление:
		// выключить ключ ЭПК, ручку 395 вручную в экстренное, зарядить ТМ.
		public bool EpkVentOpen;

		// Кран реально работает только когда компонент включён (учёт настройки
		// «Кран 395 включён»). Патчи проверяют это, иначе при выключенном кране
		// ванильная BrakeSystem тоже останется отключённой.
		public bool ValveActive { get { return isInitialized && isActiveAndEnabled; } }
		internal bool CanControlBrakePipe
		{
			get { return ValveActive && CutoutOpen && GetCombineCockPosition() == 1; }
		}

		internal bool EmergencyBrakeVentActive => ValveActive && Te3Net.LocomotiveHasOwner(car)
			&& (CombineCockAtEmergency || EpkVentOpen);

		internal bool CanStabilizeBrakePipe(Brakeset brakeset)
		{
			return CanControlBrakePipe && bs.brakeset == brakeset && state == 1
				&& virtualER > NOMINAL_PIPE + 0.0001f && !EmergencyBrakeVentActive;
		}

		internal bool CanRestoreNominalBrakeReference(Brakeset brakeset)
		{
			return CanControlBrakePipe && bs.brakeset == brakeset && state == 1
				&& !EmergencyBrakeVentActive && Mathf.Abs(virtualER - NOMINAL_PIPE) <= 0.0001f
				&& Mathf.Abs(TE3BrakeWave.GetUnsmoothed(bs) - TE3BrakeWave.Atmosphere - NOMINAL_PIPE) <= 0.015f;
		}

		public void CutTractionForCoasting()
		{
			if (!Te3Net.IsAuthority || !isInitialized)
				return;
			SetVal(throttleDrvPortId, 0f);
			if (bs != null && !Te3Net.LocomotiveHasOwner(car))
				bs.trainBrakeCutout = false;
			ownTraction?.CutPowerForCoasting();
		}

		// Секция, из-за которой ТМ всего локомотива держится в атмосфере
		// (комбинированный кран вправо или срыв ЭПК). Нужна только для
		// понятной строки в логе.
		private TE3_395_Behavior consistEmergencySource;
		private bool consistEmergencyLogged;

		// Стрелки.

		// Звук.
		private static AudioMixerGroup s_engineMixerGroup;
		private static AudioMixerGroup s_cabMixerGroup;

		private AudioSource compressorSource;
		private AudioSource click395Source;
		private AudioSource hiss395Source;
		private AudioSource charge395Source;
		private AudioSource click254Source;
		private AudioSource airCharge254Source;
		private AudioSource airRelease254Source;
		private readonly AudioSource[] blowdownAudio = new AudioSource[4];

		// Продувка.
		private bool blowdownInitialized;
		private readonly ParticleSystem[] blowdownVFX = new ParticleSystem[4];
		private readonly float[] blowdownTimers = new float[4];

		private float lastEradicateTime;
		private bool wasInteriorLoaded;
		private bool interiorEventHooked;
		private bool silentGateLogged;
		private bool silentLateLogged;

		// Переиспользуемые буферы, чтобы не аллоцировать в каждом кадре.
		private readonly List<AudioSource> audioSourceBuffer = new List<AudioSource>(64);
		private readonly List<AudioSource> interiorAudioBuffer = new List<AudioSource>(64);

		private void Start()
		{
			car = GetComponent<TrainCar>();
			bs = car != null ? car.brakeSystem : null;
			ownTraction = GetComponent<TractionOverride>();
			// Выхлоп 2Д100: свой дым + шиммер на каждой секции.
			Te3ExhaustSystem.Attach(car);
			ReadSettings();
			TE3Log.V("LIM", "лимитер вкл=" + Main.Settings.SpeedLimitEnabled
				+ " старт=" + Main.Settings.SpeedLimitStartKmh.ToString("F1")
				+ " предел=" + Main.Settings.SpeedLimitKmh.ToString("F1")
				+ " сила=" + (Main.Settings.SpeedLimitHoldForceN / 1000f).ToString("F0") + "кН/секция");
			Log("Start: car=" + (car != null) + " bs=" + (bs != null)
				+ " кранов в поезде=" + (car != null && car.trainset != null ? car.trainset.cars.Count : 0)
				+ " интерьер=" + (car != null && car.loadedInterior != null));
			// Снимок живой кабины снимаем по событию загрузки интерьера.
			if (car != null)
			{
				car.InteriorLoaded += OnInteriorLoaded;
				interiorEventHooked = true;
			}
			if (!valveEnabled)
			{
				Log("Кран 395 выключен в настройках — компонент отключён.");
				enabled = false;
				return;
			}
			TE3Log.Write("395", "Настройки: крана=" + valveEnabled + " звук=" + soundsEnabled
				+ " громкость=" + soundVolume + " ТЦ=" + maxCylinderPressure);
			StartCoroutine(InitRoutine());
		}

		// ------------------------------------------------------------------
		// HUD
		// ------------------------------------------------------------------

		// Подписка на HUDChanged нужна, чтобы поймать момент, когда игра
		// пересобрала HUD под наш тепловоз: в этот момент все приборы
		// пересоздаются, и значения надо залить заново. Подписываемся один раз
		// на всю жизнь компонента — иначе обработчик накапливался бы на
		// каждом пересоздании HUD.
		private void AttachHudHandlerOnce()
		{
			if (hudHandlerAttached)
			{
				return;
			}
			try
			{
				HUDInterfacer interfacer = SingletonBehaviour<HUDInterfacer>.Instance;
				if (interfacer == null)
				{
					return;
				}
				interfacer.HUDChanged += OnHudChanged;
				hudHandlerAttached = true;
			}
			catch (Exception)
			{
			}
		}

		private void DetachHudHandler()
		{
			if (!hudHandlerAttached)
			{
				return;
			}
			hudHandlerAttached = false;
			try
			{
				HUDInterfacer interfacer = SingletonBehaviour<HUDInterfacer>.Instance;
				if (interfacer != null)
				{
					interfacer.HUDChanged -= OnHudChanged;
				}
			}
			catch (Exception)
			{
			}
		}

		// Наш ли сейчас вагон на экране. Если секция ведомая, HUD всё равно
		// рисуется от того вагона, в кабине которого сидит машинист.
		private bool IsHudTargetCar()
		{
			try
			{
				HUDInterfacer interfacer = SingletonBehaviour<HUDInterfacer>.Instance;
				return interfacer != null && interfacer.currentCar == car;
			}
			catch (Exception)
			{
				return false;
			}
		}

		private void OnHudChanged(HUDInterfacer.HUDChangeEvent evt)
		{
			if (hudFeeder == null)
			{
				return;
			}
			bool target = IsHudTargetCar();
			hudFeeder.RefreshProvider();
			hudFeeder.EnsureSubscribed(target);
			if (target && evt.newControls != null)
			{
				hudFeeder.ForcePush();
			}
		}

		private void ReadSettings()
		{
			TE3ModSettings settings = Main.Settings;
			if (settings == null)
			{
				return;
			}
			valveEnabled = Te3Net.SimulationSettings.ValveEnabled;
			soundsEnabled = settings.ValveSoundsEnabled;
			soundVolume = settings.SoundVolume;
			float pressure = Te3Net.SimulationSettings.MaxCylinderPressure;
			maxCylinderPressure = pressure > 0f ? pressure : DEFAULT_MAX_CYLINDER;
		}

		public void RefreshSessionSettings()
		{
			if (car == null)
				return;
			ReadSettings();
			if (enabled == valveEnabled)
				return;
			enabled = valveEnabled;
			if (!enabled)
				StopAllCoroutines();
			else if (!isInitialized)
				StartCoroutine(InitRoutine());
		}

		private void OnDestroy()
		{
			TE3PatchCache.UnregisterValve(bs);
			StopAllCoroutines();
			// Предохранитель пуска держит делегат на этот компонент: без
			// отписки уничтоженная секция висит в simFlow до конца сессии
			// (переспавн = +1 висячий делегат).
			if (starterFuseHooked && starterFuse != null)
			{
				try
				{
					starterFuse.StateUpdated -= OnStarterFuseChanged;
				}
				catch (Exception)
				{
				}
				starterFuseHooked = false;
			}
			starterFuse = null;
			SimPortReader.Forget(car);
			DetachHudHandler();
			if (hudFeeder != null)
			{
				hudFeeder.Dispose();
				hudFeeder = null;
			}
			if (interiorEventHooked && car != null)
			{
				car.InteriorLoaded -= OnInteriorLoaded;
				interiorEventHooked = false;
			}
			DestroySource(compressorSource);
			DestroySource(click395Source);
			DestroySource(hiss395Source);
			DestroySource(charge395Source);
			DestroySource(click254Source);
			DestroySource(airCharge254Source);
			DestroySource(airRelease254Source);
			for (int i = 0; i < blowdownAudio.Length; i++)
			{
				DestroySource(blowdownAudio[i]);
			}
		}

		// Множитель тишины гейта запуска. Если гейт не создан или не
		// готов, берём 1, то есть звук идёт как обычно: гейт не должен
		// уметь навсегда заглушить компрессор.
		private float CompressorGate()
		{
			if (engineGate == null)
			{
				engineGate = GetComponent<TE3EngineSoundGate>();
			}
			if (engineGate == null)
			{
				return 1f;
			}
			float g = engineGate.Gain;
			return g < 0f ? 0f : (g > 1f ? 1f : g);
		}

		private static void DestroySource(AudioSource source)
		{
			if (source != null)
			{
				Object.Destroy(source);
			}
		}

		private static void Log(string message)
		{
			TE3Log.Write("395", message);
		}

		// ------------------------------------------------------------------
		// Инициализация портов
		// ------------------------------------------------------------------

		private IEnumerator InitRoutine()
		{
			int retries = 0;
			Component sim = null;
			PropertyInfo flowProp = null;
			while (sim == null && retries < 20)
			{
				yield return new WaitForSeconds(0.5f);
				retries++;
				Component[] components = GetComponentsInChildren<Component>(true);
				for (int i = 0; i < components.Length && sim == null; i++)
				{
					Component c = components[i];
					if (c == null)
					{
						continue;
					}
					flowProp = c.GetType().GetProperty("SimulationFlow", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (flowProp != null)
					{
						sim = c;
					}
				}
			}
			if (sim != null && flowProp != null)
			{
				TE3Log.Write("INIT", "Найден sim=" + sim.GetType().Name + " на " + PathOf(sim.transform)
					+ ", попыток=" + retries);
				try
				{
					object simFlow = flowProp.GetValue(sim, null);
					if (simFlow is LocoSim.Implementations.SimulationFlow flow)
						cabSimulationInputs.Bind(flow);
				if (simFlow != null)
				{
					FieldInfo[] fields = simFlow.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
for (int i = 0; i < fields.Length; i++)
					{
						FieldInfo f = fields[i];
						if (!typeof(IDictionary).IsAssignableFrom(f.FieldType))
						{
							continue;
						}
						// В SimulationFlow два словаря: порты и предохранители.
						// Предохранители — не порты, нам они не нужны.
						if (f.Name.IndexOf("port", System.StringComparison.OrdinalIgnoreCase) < 0)
						{
							continue;
						}
						IDictionary dict = f.GetValue(simFlow) as IDictionary;
						if (dict == null)
						{
							continue;
						}
						foreach (DictionaryEntry entry in dict)
						{
							if (entry.Key == null || entry.Value == null)
							{
								continue;
							}
							try
							{
								object portObj = entry.Value;
								PropertyInfo valueProp = portObj.GetType().GetProperty("Value");
								fPorts[entry.Key.ToString()] = new FastPort(portObj, valueProp);
							}
							catch (Exception e)
							{
								TE3Log.Write("INIT", "Порт '" + entry.Key + "' пропущен: " + e.GetType().Name + " " + e.Message);
							}
						}
					}
				}
				trainBrakePortId = ResolvePort(TrainBrakePortIds, "поездной тормоз");
				locoBrakePortId = ResolvePort(LocoBrakePortIds, "независимый тормоз 254");
				cock254OnePortId = ResolvePort(Cock254OnePortIds, "разобщительный кран 254 №1");
				cock254TwoPortId = ResolvePort(Cock254TwoPortIds, "разобщительный кран 254 №2");
				cutoutPortId = ResolvePort(CutoutPortIds, "кран разрезания");
				hornPortId = ResolvePort(HornPortIds, "сигнал");
				grezPortId = ResolvePort(GrezPortIds, "манометр ГР");
				urPortId = ResolvePort(UrPortIds, "манометр УР");
				tmPortId = ResolvePort(TmPortIds, "манометр ТМ");
				tcPortId = ResolvePort(TcPortIds, "манометр ТЦ");
				genVoltagePortId = ResolvePort(GenVoltagePortIds, "напряжение генератора");
				genCurrentPortId = ResolvePort(GenCurrentPortIds, "ток генератора");
				batCurrentPortId = ResolvePort(BatCurrentPortIds, "ток заряда батареи");
				ctrlVoltagePortId = ResolvePort(CtrlVoltagePortIds, "напряжение цепей управления");
				tempWater1PortId = ResolvePort(TempWater1PortIds, "температура воды 1 секции");
				oilPressure1PortId = ResolvePort(OilPressure1PortIds, "давление масла 1 секции");
				oilTempPortId = ResolvePort(OilTempPortIds, "температура масла");
				fuelPressurePortId = ResolvePort(FuelPressurePortIds, "давление топлива");
			contactorAirPortId = ResolvePort(ContactorAirPortIds, "воздух пневмоконтакторов");
			obsheePortId = ResolvePort(ObsheeControlPortIds, "общее управление");
			mashinamiPortId = ResolvePort(MashinamiControlPortIds, "управление машинами");
			manometryOnPortId = ResolvePort(ManometryOnPortIds, "питание приборов");
			fuelPump1PortId = ResolvePort(FuelPump1PortIds, "топливный насос 1 секции");
			ignitionPortId = ResolvePort(IgnitionPortIds, "пуск дизеля");
			emergencyEngineOffPortId = ResolvePort(EmergencyEngineOffPortIds, "перекрытие подачи топлива");
			// Вторая секция. Порты есть на каждом ТЭ-3, но цифры в них имеют
			// смысл только когда тепловоз собран из двух секций: тогда сюда
			// выводим состояние соседней секции. Проверка молчаливая, чтобы
			// отчёт о сети оставался полным и для односекционного пуска.
			tempWater2PortId = FindPort(TempWater2PortIds);
			oilPressure2PortId = FindPort(OilPressure2PortIds);

			// Охлаждение. Порты есть на каждом ТЭ-3 (подтверждено разведкой),
			// но проверка молчаливая — на односекционном пуске смысла меньше.
			zhVerhPortId = FindPort(ZhVerhPortIds);
			zhLeftPortId = FindPort(ZhLeftPortIds);
			zhRightPortId = FindPort(ZhRightPortIds);
			muftaPortId = FindPort(MuftaVentPortIds);

			// Команды второй секции живут на вагоне ведущей кабины: там стоят
			// тумблер «топливный насос 2» и кнопка «пуск 2 секции». Разрешаем
			// их молча, потому что на односекционном пуске они бессмысленны.
			start2SectionPortId = FindPort(Start2SectionPortIds);
			fuelPump2PortId = FindPort(FuelPump2PortIds);
			ResolveStarterFuse();

				engineRpmPortId = FindPort(EngineRpmPortIds);
				engineOnPortId = FindPort(EngineOnPortIds);
				wheelSpeedPortId = FindPort(WheelSpeedPortIds);
				throttleNotchPortId = FindPort(ThrottleNotchPortIds);
				genVoltageReadPortId = FindPort(GenVoltageReadPortIds);
				genPowerOutPortId = FindPort(GenPowerOutPortIds);
				tmAmpsPerTmPortId = FindPort(TmAmpsPerTmPortIds);
				tmVoltsPortId = FindPort(TmVoltsPortIds);
				tmFieldFluxPortId = FindPort(TmFieldFluxPortIds);
				tmTotalAmpsPortId = FindPort(TmTotalAmpsPortIds);
		sandPortId = FindPort(SandLevelPortIds);
		fuelPortId = FindPort(FuelLevelPortIds);
		oilPortId = FindPort(OilLevelPortIds);
				transmissionTorquePortId = FindPort(TransmissionTorquePortIds);
				tmResistancePortId = FindPort(TmResistancePortIds);
				tmRpmPortId = FindPort(TmRpmPortIds);
				tmRpmNormalizedPortId = FindPort(TmMaxRpmPortIds);
genThrottlePortId = FindPort(GenThrottlePortIds);
	genLoadTorquePortId = FindPort(GenLoadTorquePortIds);
	genExcitationPortId = FindPort(GenExcitationPortIds);
	genPowerInPortId = FindPort(GenPowerInPortIds);
	genGoalPowerPortId = FindPort(GenGoalPowerPortIds);
	genGoalRpmNormPortId = FindPort(GenGoalRpmNormPortIds);
	genDynBrakePortId = FindPort(GenDynBrakePortIds);
	tmEffectiveResPortId = FindPort(TmEffectiveResPortIds);
	tmTorqueOutPortId = FindPort(TmTorqueOutPortIds);
	tmActiveConfigPortId = FindPort(TmActiveConfigPortIds);
	tmPendingConfigPortId = FindPort(TmPendingConfigPortIds);
	tmWorkingMotorsPortId = FindPort(TmWorkingMotorsPortIds);
	tmCurrentLimitPortId = FindPort(TmCurrentLimitPortIds);
	tmPowerInPortId = FindPort(TmPowerInPortIds);
	tmPowerOutPortId = FindPort(TmPowerOutPortIds);
	tmContactorPortId = FindPort(TmContactorPortIds);
	tmDynBrakePortId = FindPort(TmDynBrakePortIds);
	tmTmsStatePortId = FindPort(TmTmsStatePortIds);
	transmissionTorqueInPortId = FindPort(TransmissionTorqueInPortIds);
	transmissionGearPortId = FindPort(TransmissionGearPortIds);
	tractionTorquePortId = FindPort(TractionTorquePortIds);
	tractionWheelRpmPortId = FindPort(TractionWheelRpmPortIds);
	deThrottlePortId = FindPort(DeThrottlePortIds);
	deLoadTorquePortId = FindPort(DeLoadTorquePortIds);
	deRpmNormPortId = FindPort(DeRpmNormPortIds);
	deMaxPowerPortId = FindPort(DeMaxPowerPortIds);
	slugsTotalAmpsPortId = FindPort(SlugsTotalAmpsPortIds);
	slugsEffResPortId = FindPort(SlugsEffResPortIds);
	slugsExtAmpsPortId = FindPort(SlugsExtAmpsPortIds);
				slugsExtResPortId = FindPort(SlugsExtResPortIds);
				reverserPortId = FindPort(ReverserPortIds);
				throttleDrvPortId = FindPort(DriverThrottlePortIds);
				reverserDrvPortId = FindPort(DriverReverserPortIds);
				genFuseOffPortId = FindPort(GenFuseOffPortIds);
				genExtLimitPortId = FindPort(GenExtLimitPortIds);
				tmFuseOffPortId = FindPort(TmFuseOffPortIds);
				combineCockPortId = FindPort(CombineCockPortIds);
				TE3Log.Write("PORTS", "портов в sim=" + fPorts.Count
					+ " поездной=" + trainBrakePortId
					+ " 254=" + locoBrakePortId
					+ " краны254=" + cock254OnePortId + "/" + cock254TwoPortId
					+ " разрезание=" + cutoutPortId
					+ " сигнал=" + hornPortId
					+ " | манометры: " + DescribeGaugePorts()
					+ " | тяга: U_ген=" + genVoltagePortId + " I_ген=" + genCurrentPortId
					+ " I_бат=" + batCurrentPortId + " U_упр=" + ctrlVoltagePortId
					+ " двигатель=" + GetVal("de.ENGINE_ON") + " обороты=" + GetVal("de.RPM_NORMALIZED")
					+ " | тепловой режим: вода1=" + tempWater1PortId
					+ " P_масла1=" + oilPressure1PortId + " t_масла=" + oilTempPortId
					+ " P_топл=" + fuelPressurePortId + " P_конт=" + contactorAirPortId
				+ " (2-я секция: вода2=" + (tempWater2PortId ?? "<нет>")
				+ " P_масла2=" + (oilPressure2PortId ?? "<нет>") + ")"
				+ " команды 2-й секции: пуск2=" + (start2SectionPortId ?? "<нет>")
				+ " насос2=" + (fuelPump2PortId ?? "<нет>")
				+ " fuse=" + StarterFuseId + (starterFuseKnown ? "=" + (starterFuseOn ? "вкл" : "выкл") : "=<нет>")
				+ " | секции: " + Te3Sections.Describe(car)
					+ " | включение: общее=" + (obsheePortId ?? "<нет>")
					+ " машинами=" + (mashinamiPortId ?? "<нет>")
					+ " приборы=" + (manometryOnPortId ?? "<нет>")
					+ " насос=" + (fuelPump1PortId ?? "<нет>")
					+ " пуск=" + (ignitionPortId ?? "<нет>")
					+ " клапан=" + (emergencyEngineOffPortId ?? "<нет>")
					+ " | модель: " + thermal.Describe());
				}
				catch (Exception e)
				{
					// Падение здесь раньше убивало весь InitRoutine — и мод молчал.
					TE3Log.Write("INIT", "СБОЙ разбора портов: " + e);
				}
			}
			else
			{
				TE3Log.Write("INIT", "sim НЕ НАЙДЕН за " + retries + " попыток.");
			}
			try
			{
				SetupAudio();
			}
			catch (Exception ex)
			{
				TE3Log.Write("AUDIO", "SetupAudio ОШИБКА: " + ex);
			}
			if (trainBrakePortId == null)
			{
				// Без ручки поездного тормоза кран работать не может. Отключаем
				// себя, чтобы ванильная BrakeSystem продолжила считать тормоза.
				Log("[ОШИБКА] Не найден порт ручки поездного тормоза (" + string.Join("/", TrainBrakePortIds) + ") — кран отключён.");
				enabled = false;
				yield break;
			}
			TE3Log.Write("PORTS", "всего портов=" + fPorts.Count + ", список: " + string.Join(", ", fPorts.Keys));
			Te3MpDiagnostics.RegisterPorts(car, fPorts);
			isInitialized = true;
			if (isActiveAndEnabled)
				TE3PatchCache.RegisterValve(bs, this);
			Te3ThermalSave.Restore(car, thermal);
			hudFeeder = new TE3HudFeeder(car, this);
			hudFeeder.Create();
			TE3Log.Write("INIT", "Кран 395 инициализирован.");
			TE3Log.Flush();
		}

		private void OnEnable()
		{
			if (isInitialized)
				TE3PatchCache.RegisterValve(bs, this);
		}

		private void OnDisable()
		{
			TE3PatchCache.UnregisterValve(bs);
		}

		private string ResolvePort(string[] candidates, string what)
		{
			string id = FindPort(candidates);
			if (id != null)
			{
				return id;
			}
			// Подсказка: похожие порты в этом же sim — сразу видно в логе,
			// как порт назван на самом деле.
			string similar = FindSimilarPorts(candidates[0]);
			TE3Log.Write("PORTS", "[ВНИМАНИЕ] Порт '" + what + "' не найден. Пробовали: "
				+ string.Join(", ", candidates) + ". Похожее в sim: " + similar);
			return null;
		}

		// Молчаливый поиск: для портов, без которых можно обойтись.
		private string FindPort(string[] candidates)
		{
			for (int i = 0; i < candidates.Length; i++)
			{
				if (fPorts.ContainsKey(candidates[i]))
				{
					return candidates[i];
				}
			}
			return null;
		}

		private string FindSimilarPorts(string sample)
		{
			// "brake.EXT_IN" -> ищем порты, где есть и "brake" и "EXT_IN"
			int dot = sample.IndexOf('.');
			string head = dot > 0 ? sample.Substring(0, dot) : sample;
			System.Text.StringBuilder sb = new System.Text.StringBuilder();
			int count = 0;
			foreach (KeyValuePair<string, FastPort> pair in fPorts)
			{
				string key = pair.Key;
				if (key.IndexOf(head, StringComparison.OrdinalIgnoreCase) < 0)
				{
					continue;
				}
				if (sb.Length > 0)
				{
					sb.Append(", ");
				}
				sb.Append(key);
				if (++count >= 12)
				{
					sb.Append(", ...");
					break;
				}
			}
			return count == 0 ? "<нет похожих>" : sb.ToString();
		}

		private float GetVal(string id)
		{
			if (string.IsNullOrEmpty(id))
			{
				return 0f;
			}
			FastPort port;
			return fPorts.TryGetValue(id, out port) ? port.Get() : 0f;
		}

		// ------------------------------------------------------------------
		// Звук
		// ------------------------------------------------------------------

		private static AudioMixerGroup GetEngineMixerGroup()
		{
			if (s_engineMixerGroup == null)
			{
				// Сначала пробуем сам ТЭ-3, потом ванильный DE6 — у него
				// гарантированно есть аудиопрефаб с LayeredAudio.
				string[] liveryIds = { "TE-3 7806", "TE-3", "TE3", "LocoDE6" };
				string preferredPath = "[sim] Engine/ElectricMotor_Layered";
				for (int i = 0; i < liveryIds.Length && s_engineMixerGroup == null; i++)
				{
					TrainCarLivery livery;
					if (!Globals.G.Types.TryGetLivery(liveryIds[i], out livery))
					{
						continue;
					}
					s_engineMixerGroup = ResolveMixerGroup(livery, preferredPath);
				}
			}
			return s_engineMixerGroup;
		}

		private static AudioMixerGroup ResolveMixerGroup(TrainCarLivery livery, string preferredPath)
		{
			if (livery == null || livery.parentType == null || livery.parentType.audioPrefab == null)
			{
				return null;
			}
			Transform audioPrefab = livery.parentType.audioPrefab.transform;
			if (preferredPath != null)
			{
				Transform preferred = audioPrefab.Find(preferredPath);
				if (preferred != null)
				{
					LayeredAudio layered = preferred.GetComponent<LayeredAudio>();
					if (layered != null && layered.audioMixerGroup != null)
					{
						return layered.audioMixerGroup;
					}
				}
			}
			// Запасной путь: любой LayeredAudio аудиопрефаба.
			LayeredAudio[] all = audioPrefab.GetComponentsInChildren<LayeredAudio>(true);
			for (int i = 0; i < all.Length; i++)
			{
				if (all[i] != null && all[i].audioMixerGroup != null)
				{
					return all[i].audioMixerGroup;
				}
			}
			return null;
		}

		private static AudioMixerGroup GetCabMixerGroup()
		{
			if (s_cabMixerGroup == null)
			{
				AudioManager audioManager = DV.Utils.SingletonBehaviour<AudioManager>.Instance;
				if (audioManager != null)
				{
					s_cabMixerGroup = audioManager.cabGroup;
				}
			}
			return s_cabMixerGroup;
		}

		private void SetupAudio()
		{
			AudioMixerGroup engineGroup = GetEngineMixerGroup();
			AudioMixerGroup cabGroup = GetCabMixerGroup();

			// ВАЖНО: у источников, на которых играется PlayOneShot (щелчки 395 и
			// 254), volume должен быть 1 — volumeScale в PlayOneShot умножается на
			// него. При 0 щелчок не слышен вообще.
			compressorSource = AddSource(gameObject, 5f, 60f, 0f, true, engineGroup);
			click395Source = AddSource(gameObject, CAB_MIN_DISTANCE, CAB_MAX_DISTANCE, 1f, false, cabGroup);
			hiss395Source = AddSource(gameObject, CAB_MIN_DISTANCE, CAB_MAX_DISTANCE, 0f, true, cabGroup);
			charge395Source = AddSource(gameObject, CAB_MIN_DISTANCE, CAB_MAX_DISTANCE, 0f, true, cabGroup);
			click254Source = AddSource(gameObject, CAB_MIN_DISTANCE, CAB_MAX_DISTANCE, 1f, false, cabGroup);
			airCharge254Source = AddSource(gameObject, CAB_MIN_DISTANCE, CAB_MAX_DISTANCE, 0f, true, cabGroup);
			airRelease254Source = AddSource(gameObject, CAB_MIN_DISTANCE, CAB_MAX_DISTANCE, 0f, true, cabGroup);

			// Громкость из настроек применяется к источникам с постоянной громкостью.
			click395Source.volume = soundVolume;
			click254Source.volume = soundVolume;

			TE3Log.Write("AUDIO", "SetupAudio: engineGrp=" + GroupName(engineGroup)
				+ " cabGrp=" + GroupName(cabGroup)
				+ " громкость=" + soundVolume
				+ " дистанция кабины min=" + CAB_MIN_DISTANCE + " max=" + CAB_MAX_DISTANCE);
			ReportSourceDistance();
		}

		// На М62 источники висят на корне кузова с maxDistance=3, и там кабина
		// рядом. У ТЭ-3 корень кузова далеко от кабины, поэтому 3 метра глушили
		// всё: источник ставим с большим радиусом.
		private void ReportSourceDistance()
		{
			Camera cam = Camera.main;
			if (cam == null || click395Source == null)
			{
				return;
			}
			Vector3 sourcePos = click395Source.transform.position;
			float dist = Vector3.Distance(cam.transform.position, sourcePos);
			float rolloff = click395Source.maxDistance <= 0f
				? 1f
				: Mathf.Clamp01(click395Source.minDistance / Mathf.Max(0.01f, dist));
			TE3Log.Write("AUDIO", "Источник в " + click395Source.transform.name
				+ ", камера " + cam.name + ": расстояние=" + dist.ToString("F1") + " м"
				+ ", затухание~" + Mathf.RoundToInt(rolloff * 100f) + "%"
				+ ", mixer=" + GroupName(click395Source.outputAudioMixerGroup));
		}

		private static string GroupName(AudioMixerGroup group)
		{
			if (group == null)
			{
				return "<нет>";
			}
			return (group.name != null && group.name.Length > 0) ? group.name : "<без имени>";
		}

		private static AudioSource AddSource(GameObject owner, float minDistance, float maxDistance, float volume, bool loop, AudioMixerGroup group)
		{
			AudioSource source = owner.AddComponent<AudioSource>();
			source.spatialBlend = 1f;
			source.minDistance = minDistance;
			source.maxDistance = maxDistance;
			source.volume = volume;
			source.priority = 128;
			source.loop = loop;
			source.outputAudioMixerGroup = group;
			return source;
		}

		// ------------------------------------------------------------------
		// Пневматика
		// ------------------------------------------------------------------

		private void UpdateSmeRole()
		{
			IsSmeConsist = false;
			IsSmeFollower = false;
			IsSmeSchemeAssembled = false;
			if (car == null || car.trainset == null || car.trainset.cars == null)
			{
				isLeadingSection = true;
				return;
			}
			RefreshPowerGroup();
			var sections = powerGroupCache;
			if (sections.Count < 2)
			{
				SetLeader(this, "одиночная секция");
				return;
			}
			IsSmeConsist = true;

			TE3_395_Behavior cutoutOpenValve = null;
			TE3_395_Behavior cabValve = null;
			int cabCount = 0;
			TE3_395_Behavior cutoutHandleCab = null;
			int cutoutHandleCount = 0;
			TE3_395_Behavior reverserHandleCab = null;
			int reverserHandleCount = 0;
			foreach (TrainCar other in sections)
			{
				TE3_395_Behavior valve = Te3Sections.Behavior(other);
				if (valve == null)
					continue;
				if (valve.CutoutOpen)
					cutoutOpenValve = valve;
				if (DetachableHandle.CutoutHandleInstalled(other))
				{
					cutoutHandleCount++;
					cutoutHandleCab = valve;
				}
				if (DetachableHandle.Find(other, DetachableHandle.Kind.Reverser)?.Installed == true)
				{
					reverserHandleCount++;
					reverserHandleCab = valve;
				}
				if (valve.IsDriverCab())
				{
					cabCount++;
					cabValve = valve;
				}
			}
			TE3_395_Behavior leader;
			string reason;
			TE3_395_Behavior remembered = RememberedLeader(sections);
			if (cutoutHandleCount == 1)
			{
				leader = cutoutHandleCab;
				reason = "вставлена рукоятка 367";
			}
			else if (reverserHandleCount == 1)
			{
				leader = reverserHandleCab;
				reason = "вставлена рукоятка реверсора";
			}
			else if (remembered != null && (cabCount != 1 || remembered.HasActiveCabControls()))
			{
				leader = remembered;
				reason = "удержана прежняя ведущая секция";
			}
			else if (cabCount == 1)
			{
				leader = cabValve;
				reason = "машинист в кабине";
			}
			else
			{
				leader = Te3Sections.Behavior(sections[0]) ?? this;
				reason = "первая секция группы";
			}
			// Пишем в общий слот ДО SetLeader: следующий вагон поезда в этом
			// же кадре прочитает уже согласованное значение.
			RememberLeader(sections, leader);
			SetLeader(leader, reason);
			IsSmeFollower = leader != this;

			bool allFollowersProper = true;
			foreach (TrainCar other in sections)
			{
				TE3_395_Behavior valve = Te3Sections.Behavior(other);
				if (valve == null || valve == cutoutOpenValve)
				{
					continue;
				}
				if (valve.CurrentState != 6)
				{
					allFollowersProper = false;
					break;
				}
			}
			IsSmeSchemeAssembled = allFollowersProper;
		}

		private bool HasActiveCabControls()
		{
			return (throttleDrvPortId != null && GetVal(throttleDrvPortId) > 0.02f)
				|| (reverserDrvPortId != null && Mathf.Abs(GetVal(reverserDrvPortId) - 0.5f) > 0.05f);
		}

		private bool IsDriverCab()
		{
			return car != null && (Te3Net.MultiplayerActive
				? Te3Net.TryGetCabOwner(car, out _)
				: car == PlayerManager.Car && car.loadedInterior != null);
		}

		// Машинист в кабине этой секции, и рукоятка 367 вставлена. Нужна
		// пневматике: там рабочей считается кабина с открытой блокировкой.
		private bool IsDriverCabWithInstalledCutout()
		{
			bool occupied = Te3Net.MultiplayerActive
				? Te3Net.TryGetCabOwner(car, out _)
				: IsDriverCab();
			return occupied && (!Te3Net.WantsHandle(DetachableHandle.Kind.BrakeCutout)
				|| DetachableHandle.CutoutHandleInstalled(car));
		}

		// Ванильный предохранитель пускателя этой секции. На секции Б это
		// единственное, что машинист переключает в её кабине, поэтому
		// состояние fuse важно напрямую, а не через «нижний уровень» цепочки.
		private void ResolveStarterFuse()
		{
			starterFuseKnown = false;
			starterFuse = null;
			if (car == null)
			{
				return;
			}
			SimController sim = car.GetComponentInChildren<SimController>();
			if (sim == null || sim.simFlow == null)
			{
				return;
			}
			Fuse fuse;
			if (!sim.simFlow.TryGetFuse(StarterFuseId, out fuse, true) || fuse == null)
			{
				if (!starterFuseWarned)
				{
					starterFuseWarned = true;
					TE3Log.Write("SECT", "[ВНИМАНИЕ] предохранитель " + StarterFuseId
						+ " не найден на " + Te3Sections.Name(car)
						+ " — секцию Б нельзя будет завести из кабины А.");
				}
				return;
			}
			starterFuse = fuse;
			starterFuseKnown = true;
			starterFuseLastState = fuse.State;
			starterFuseOn = fuse.State;
			if (!starterFuseHooked)
			{
				starterFuseHooked = true;
				fuse.StateUpdated += OnStarterFuseChanged;
			}
		}

		private void OnStarterFuseChanged(bool newState)
		{
			starterFuseLastState = newState;
			RefreshStarterFuse(true);
		}

		// Состояние обновляем и по событию, и опросом: событие приходит не
		// в каждом кадре, а разрешение пуска проверяется каждый кадр.
		private void RefreshStarterFuse(bool fromEvent)
		{
			if (starterFuse == null)
			{
				return;
			}
			starterFuseOn = starterFuse.State;
			if (starterFuseOn == starterFuseLastState && !fromEvent)
			{
				return;
			}
			starterFuseLastState = starterFuseOn;
			if (Time.time - lastStarterFuseLogTime >= 0.5f)
			{
				lastStarterFuseLogTime = Time.time;
				TE3Log.Write("SECT", "fuse " + StarterFuseId + " на "
					+ Te3Sections.Name(car) + " = " + (starterFuseOn ? "ВКЛ" : "ВЫКЛ")
					+ " | роль секции=" + (isLeadingSection ? "А" : "Б"));
				TE3Log.Flush();
			}
		}

		// Ведущая секция со стороны второй. null, если ведущая — мы сами или
		// второй секции в поезде нет.
		//
		// Важно: возвращаем только СВОЁ значение lastLeader, вычисленное в
		// начале этого же FixedUpdate. Обращаться к полям соседнего
		// компонента здесь нельзя: секции выполняют FixedUpdate по очереди, и
		// в кадре смены кабины первая уже переписала роль, а вторая ещё
		// хранит старую. Тогда обе указывают друг на друга, и цепочка
		// разрешений уходит в бесконечную рекурсию — процесс падает с
		// 0xC0000005 в ntdll.dll без стека. Наше собственное значение от
		// порядка вызовов не зависит, и цепочка всегда не длиннее одного
		// шага: ведомая спрашивает ведущую, ведущая спрашивает себя.
		private TE3_395_Behavior LeaderBehavior()
		{
			if (!IsSmeConsist || lastLeader == null || lastLeader == this)
			{
				return null;
			}
			return lastLeader;
		}

		// Страховка от зацикливания больше не нужна: цепочка разрешений
		// нерекурсивная (см. LocalMachineControlsEnabled) и всегда длиной в
		// один шаг. Раньше здесь стоял счётчик глубины — он маскировал
		// взаимные ссылки А→Б→А, превращая падение в отказ по правам. Именно
		// поэтому «цепочка зациклилась» в логе означало не защиту, а
		// настоящую поломку: обе секции теряли разрешение и гасили
		// работающие дизели.

		// Откуда идут команды на эту секцию. Пока дизель работает, источник
		// тот, из которого его запустили, и переход машиниста в другую кабину
		// его не меняет. Дизель заглушен — источник забывается, и следующий
		// пуск берётся из той кабины, где машинист находится сейчас.
		private void UpdateCommandSource()
		{
			bool engineOn = ReadEngineOn();
			if (engineOn && !wasEngineOn)
			{
				TE3_395_Behavior leader = LeaderBehavior();
				commandSource = leader != null ? leader : this;
			}
			else if (!engineOn)
			{
				commandSource = null;
			}
			wasEngineOn = engineOn;
		}

		private TE3_395_Behavior CommandSource()
		{
			// Источник держим только пока он в нашем же поезде: после
			// перестыковки или разборки тепловоза ссылка может уйти на вагон
			// чужого состава, и читать его тумблеры было бы неверно.
			if (commandSource != null && (commandSource.car == null
				|| !powerGroupCache.Contains(commandSource.car)))
			{
				commandSource = null;
			}
			if (commandSource != null)
			{
				return commandSource;
			}
			TE3_395_Behavior leader = LeaderBehavior();
			return leader != null ? leader : this;
		}

		// Команды тяги применяются только на время расчёта. Пневматику
		// состава ведёт рабочий кран без копирования положений рукояток.
		private void ForwardLeaderCommands()
		{
			TE3_395_Behavior leader = LeaderBehavior();
			if (leader == null || !leader.SectionReady)
				return;
			if (throttleDrvPortId != null && leader.throttleDrvPortId != null)
			{
				remoteThrottle = leader.GetVal(leader.throttleDrvPortId);
				SetSimulationInput(throttleDrvPortId, remoteThrottle.Value);
			}
			if (reverserDrvPortId != null && leader.reverserDrvPortId != null)
			{
				float direction = leader.GetVal(leader.reverserDrvPortId);
				remoteReverser = Vector3.Dot(car.transform.forward, leader.car.transform.forward) < 0f
					? 1f - direction : direction;
				SetSimulationInput(reverserDrvPortId, remoteReverser.Value);
			}
		}

		internal float? RemoteThrottle => remoteThrottle;
		internal float? RemoteReverser => remoteReverser;
		internal TrainCar TractionCommandCab => LeaderBehavior()?.car ?? car;

		private void SetSimulationInput(string portId, float command)
		{
			if (Te3Net.IsAuthority && portId != null && fPorts.TryGetValue(portId, out FastPort port))
				cabSimulationInputs.Set(port, command);
		}

		// Реверсор не должен сбрасываться в нейтраль при выходе из кабины и
		// возврате: при выгрузке интерьера рычаг собирается заново и встаёт в
		// нейтраль. Каждый кадр в кабине запоминаем положение, а после
		// загрузки интерьера возвращаем его на место. Если рукоятка 367 снята,
		// реверсор намеренно держится в нейтрали (DetachableHandle.HoldPort) —
		// в этом случае память не трогаем.
		private void KeepReverser()
		{
			if (reverserDrvPortId == null)
			{
				return;
			}
			DetachableHandle revHandle = DetachableHandle.Find(car, DetachableHandle.Kind.Reverser);
			bool forcedNeutral = revHandle != null && !revHandle.Installed;

			if (forcedNeutral)
			{
				// Рукоятка 367 снята — реверсор должен оставаться в нейтрали.
				reverserMemoryKnown = false;
				return;
			}

			// Восстановление после перезагрузки интерьера — ОДНОКРАТНОЕ.
			// Раньше здесь 10 секунд подряд порт возвращался к сохранённому
			// значению, и любой ход машиниста тут же отбрасывался назад:
			// рукоятка в гнезде «отскакивала» в нейтраль. Теперь пишем
			// сохранённое положение только пока рычаг стоит в
			// нейтральном дефолте (то есть его только что собрали заново),
			// и сразу уступаем, если машинист взялся за рычаг или сдвинул
			// его в любое другое положение.
			if (reverserRestorePending)
			{
				bool done = Time.time >= reverserRestoreUntil;
				if (!done && revHandle != null && revHandle.LeverGrabbed)
				{
					done = true;
				}
				if (!done && reverserMemoryKnown)
				{
					float target = reverserMemory;
					float now = GetVal(reverserDrvPortId);
					if (Mathf.Abs(now - target) <= 0.001f)
					{
						// Уже на месте.
						done = true;
					}
					else if (Mathf.Abs(now - 0.5f) > 0.02f)
					{
						// Рычаг держит другое реальное положение — это не
						// сброс при перезагрузке кабины, не трогаем.
						done = true;
					}
					else
					{
						SetVal(reverserDrvPortId, target);
						done = Mathf.Abs(GetVal(reverserDrvPortId) - target) <= 0.01f;
					}
				}
				if (done)
				{
					reverserRestorePending = false;
				}
				return;
			}
			if (car != null && car.loadedInterior != null && !forcedNeutral)
			{
				reverserMemory = GetVal(reverserDrvPortId);
				reverserMemoryKnown = true;
			}
		}

		private bool IsInConsist()
		{
			if (car == null || car.trainset == null || car.trainset.cars == null)
			{
				return false;
			}
			for (int i = 0; i < car.trainset.cars.Count; i++)
			{
				if (car.trainset.cars[i] == car)
				{
					return true;
				}
			}
			return false;
		}

		// Смена ведущей секции с логом. Решение разное у всех вагонов поезда
		// выполняется независимо каждым, но условие одно и то же, поэтому
		// результат у всех совпадает.
		private void SetLeader(TE3_395_Behavior leader, string reason)
		{
			if (lastLeader == leader && isLeaderKnown)
			{
				isLeadingSection = leader == this;
				return;
			}
			isLeaderKnown = true;
			lastLeader = leader;
			isLeadingSection = leader == this;
			TE3Log.Write("SECT", "ведущая секция: " + Te3Sections.Name(leader != null ? leader.car : null)
				+ " (" + reason + ") | эта: " + Te3Sections.Name(car)
				+ (isLeadingSection ? " роль=А" : " роль=Б"));
		}

		// ------------------------------------------------------------------
		// Кто управляет пневматикой локомотива
		//
		// Управляет та секция, в кабине которой блокировка 367 вставлена и
		// открыта: только там краны 395 и 254 механически соединены с
		// питательной и тормозной магистралями. Её ручки действуют на весь
		// тепловоз сразу — обе секции, — потому что магистрали и тормозные
		// цилиндры у локомотива общие.
		//
		// В ведомой кабине ручки 395 и 254 остаются как машинист их оставил:
		// они отрезаны от магистралей и на ход локомотива не влияют, а
		// зеркалить их движение нельзя — машинист должен видеть в отданной
		// кабине положение, в котором её оставил, иначе нельзя вернуться и
		// повторить зарядку с той же точки.
		//
		// Если 367 вставлены в обеих кабинах, ведущей считается кабина, где
		// сейчас машинист, а если он вне кабин — первая по порядку в поезде.
		// Если 367 не вставлена нигде, пневматикой локомотива не управляет
		// никто: краны отрезаны, магистраль остаётся в том состоянии, в
		// котором её оставили.
		// ------------------------------------------------------------------
		private TE3_395_Behavior pneumaticMaster = null;
		private bool pneumaticMasterKnown;
		private TE3_395_Behavior lastPneumaticMaster;

		private TE3_395_Behavior PneumaticMaster()
		{
			if (car == null || car.trainset == null)
			{
				pneumaticMaster = null;
				return null;
			}
			TE3_395_Behavior driverCab = null;
			TE3_395_Behavior first = null;
			for (int i = 0; i < car.trainset.cars.Count; i++)
			{
				TrainCar other = car.trainset.cars[i];
				if (other == null || !TE3PatchCache.IsTE3Name(other.name))
				{
					continue;
				}
				TE3_395_Behavior behavior = Te3Sections.Behavior(other);
				if (behavior == null || !behavior.CanControlBrakePipe
					|| (bs.brakeset == null ? behavior != this : behavior.bs.brakeset != bs.brakeset))
				{
					continue;
				}
				if (first == null)
				{
					first = behavior;
				}
				if (behavior.IsDriverCabWithInstalledCutout())
				{
					driverCab = behavior;
					break;
				}
			}
			pneumaticMaster = driverCab != null ? driverCab : first;
			if (!pneumaticMasterKnown || lastPneumaticMaster != pneumaticMaster)
			{
				pneumaticMasterKnown = true;
				lastPneumaticMaster = pneumaticMaster;
				TE3Log.Write("PNEU", "управление пневматикой: "
					+ (pneumaticMaster != null
						? Te3Sections.Name(pneumaticMaster.car) + " (367 вставлена)"
						: "никто, 367 не вставлена ни в одной кабине")
					+ " | секций с открытой блокировкой: "
					+ CountCutsOpen() + " | эта: " + Te3Sections.Name(car));
				TE3Log.Flush();
			}
			return pneumaticMaster;
		}

		private int CountCutsOpen()
		{
			int n = 0;
			for (int i = 0; i < car.trainset.cars.Count; i++)
			{
				TrainCar other = car.trainset.cars[i];
				if (other == null || !TE3PatchCache.IsTE3Name(other.name))
				{
					continue;
				}
				TE3_395_Behavior behavior = Te3Sections.Behavior(other);
				if (behavior != null && behavior.CutoutOpen)
				{
					n++;
				}
			}
			return n;
		}

		// Оба разобщительных крана на трубах к 254 открыты. Пока хотя бы
		// один перекрыт, локомотивный тормоз на перевод ручки не реагирует.
		public bool Cocks254Open
		{
			get
			{
				return ReadSwitch(cock254OnePortId) && ReadSwitch(cock254TwoPortId);
			}
		}

		// ------------------------------------------------------------------
		// Комбинированный кран (в игре — рукоятка Combine367)
		// ------------------------------------------------------------------
		//
		// Кран усл. №114 стоит на трубопроводе, сообщающем кран машиниста
		// с ТМ, и имеет три положения (ЧС2, рис. 250; кран 114, техописание):
		//   вправо (EXT_IN = 0)   — экстренное торможение: КМ отрезана от
		//                            ТМ, а ТМ через широкий канал пробки
		//                            сообщена с атмосферой;
		//   вверх (EXT_IN = 0.5)  — поездное: канал КМ ↔ ТМ открыт
		//                            (ЦТ-277: «поставив его ручку вертикально
		//                            вверх» — открыть комбинированный кран);
		//   влево (EXT_IN = 1)    — двойная тяга: КМ отрезана от ТМ.
		//
		// Экстренное торможение комбинированным краном разрешается «с
		// ведущего или ведомых (при двойной или многократной тяге)
		// локомотивов» (ЦТ-ЦВ-ЦЛ-ВНИИЖТ/277), поэтому сбрасывать трубу
		// в атмосфере может любая секция — даже без вставленной 367.
		//
		// Возвращает 0 — вправо (экстренное), 1 — вверх (поездное),
		// 2 — влево (двойная тяга). Если порта нет — поездное.
		// Комбинированный кран этой секции в крайнем правом
		// (экстренном) положении. Обновляется
		// каждый FixedUpdate для составной
		// проверки: экстренное с ЛЮБОЙ
		// секции должно сбрасывать ТМ на весь
		// локомотив (ЦТ-277).
		public bool CombineCockAtEmergency { get; private set; }
		public bool CombineCockDoubleTraction { get; private set; }

		private int CombineCockPosition()
		{
			if (string.IsNullOrEmpty(combineCockPortId))
			{
				return 1;
			}
			float raw = GetVal(combineCockPortId);
			// Позиция всегда реальная, без спаун-латча: префаб ТЭ-3
			// держит комбинированный кран в правом крайнем
			// (экстренное, EXT_IN=0.00) при спауне. Раньше латч до первого
			// поворота ручки возвращал "поездное", и забытое
			// экстренное не сбрасывало трубу (проверено
			// в игре 2026-12-04). Теперь позиция честная:
			// 0 — вправо (экстренное), 1 — вверх
			// (поездное), 2 — влево (двойная тяга).
			// combineCockMoved остаётся только для пометки
			// "(спаун)" в логе.
			if (!combineCockCaptured)
			{
				combineCockCaptured = true;
				combineCockSpawnRaw = raw;
			}
			if (raw != combineCockSpawnRaw)
			{
				combineCockMoved = true;
			}
			return raw < 0.25f ? 0 : (raw < 0.75f ? 1 : 2);
		}

		// ------------------------------------------------------------------
		// Сетевая синхронизация крана и реверсора (MP)
		//
		// На клиенте хост присылает актуальные значения по сети.
		// Сохраняем их в переопределения, чтобы приборы и визуал
		// показывали данные хоста, а не локальный порт (который клиент
		// не обновляет).
		// ------------------------------------------------------------------
		private byte? networkCranePos = null;
		private float? networkReverserVal = null;
		private byte? networkCombineCockPos = null;
		private float? networkEqualizingReservoir;
		private float? networkBrakeCylinder;
		private float? networkGaugeMR;
		private float? networkGaugeER;
		private float? networkGaugeBP;
		private float? networkGaugeBC;
		private const float GaugePortMaxAge = 1.5f;
		private float gaugeMrAt;
		private float gaugeErAt;
		private float gaugeBpAt;
		private float gaugeBcAt;
		private struct BrakeGaugeHandoff
		{
			public bool Initialized;
			public bool FromPort;
			public float LastTarget;
			public float Offset;
		}

		private BrakeGaugeHandoff gaugeMrHandoff;
		private BrakeGaugeHandoff gaugeErHandoff;
		private BrakeGaugeHandoff gaugeBpHandoff;
		private BrakeGaugeHandoff gaugeBcHandoff;
		private int reportedGaugeSources = -1;
		private float reportedGaugePipe;
		private float reportedGaugeCylinder;
		private float nextGaugeTargetTrace;

		internal bool TryReceiveBrakeGauge(LocoSim.Implementations.Port port, float value)
		{
			switch (port.id)
			{
				case "Grez.EXT_IN": case "Grez":
					return CaptureBrakeGauge(grezPortId, port, value, ref networkGaugeMR, ref gaugeMrAt);
				case "UR.EXT_IN": case "UR":
					return CaptureBrakeGauge(urPortId, port, value, ref networkGaugeER, ref gaugeErAt);
				case "TM.EXT_IN": case "TM":
					return CaptureBrakeGauge(tmPortId, port, value, ref networkGaugeBP, ref gaugeBpAt);
				case "TC.EXT_IN": case "TC":
					return CaptureBrakeGauge(tcPortId, port, value, ref networkGaugeBC, ref gaugeBcAt);
				default:
					return false;
			}
		}

		private bool CaptureBrakeGauge(string id, LocoSim.Implementations.Port port, float value,
			ref float? target, ref float receivedAt)
		{
			if (id == null || !fPorts.TryGetValue(id, out FastPort gauge) || !ReferenceEquals(gauge.Target, port))
				return false;
			if (value >= 0f && value <= 15f)
			{
				target = value;
				receivedAt = Time.unscaledTime;
			}
			return true;
		}

		public float EqualizingReservoirPressure => virtualER;

		public void SetGaugePressuresFromNetwork(float equalizingReservoir, float brakeCylinder)
		{
			if (equalizingReservoir >= 0f && equalizingReservoir <= TE3BrakeWave.MaxGaugePressure)
				networkEqualizingReservoir = equalizingReservoir;
			if (brakeCylinder >= 1f && brakeCylinder <= 10f)
				networkBrakeCylinder = brakeCylinder;
		}

		/// <summary>Текущая позиция крана 395 (0–6). На клиенте — из сети.</summary>
		public byte GetCranePosition()
		{
			// state уже учитывает сетевое переопределение на клиенте
			// (см. FixedUpdate): на хосте это локальный порт, на клиенте —
			// значение, присланное хостом.
			return (byte)Mathf.Clamp(state, 0, STATE_COUNT - 1);
		}

		/// <summary>Текущее значение реверсора (0.0–1.0). На клиенте — из сети.</summary>
		public float GetReverserValue()
		{
			if (networkReverserVal.HasValue)
				return networkReverserVal.Value;
			if (reverserDrvPortId != null)
				return GetVal(reverserDrvPortId);
			return 0.5f;
		}

		/// <summary>Текущая позиция комбинированного крана (0–2). На клиенте — из сети.</summary>
		public byte GetCombineCockPosition()
		{
			if (networkCombineCockPos.HasValue)
				return networkCombineCockPos.Value;
			return (byte)CombineCockPosition();
		}

		/// <summary>Установить позицию крана из сети (только клиент).</summary>
		public void SetCranePositionFromNetwork(byte position)
		{
			networkCranePos = (byte)Mathf.Clamp((int)position, 0, STATE_COUNT - 1);
			// Клиенту нужно не только «помнить» позицию, но и показать её:
			// пишем порт в обход авторитетной проверки SetVal. Без этого
			// стрелки/сектор крана оставались на локальном значении.
			float raw = networkCranePos.Value / TRAIN_BRAKE_SCALE;
			if (!Te3Net.IsAuthority && trainBrakePortId != null && Mathf.Abs(GetVal(trainBrakePortId) - raw) > 0.001f)
			{
				SetValNetwork(trainBrakePortId, raw);
			}
		}

		/// <summary>Установить значение реверсора из сети (только клиент).</summary>
		public void SetReverserFromNetwork(float value)
		{
			if (float.IsNaN(value) || float.IsInfinity(value))
				return;
			networkReverserVal = Mathf.Clamp01(value);
			if (!Te3Net.IsAuthority && reverserDrvPortId != null
				&& Mathf.Abs(GetVal(reverserDrvPortId) - networkReverserVal.Value) > 0.001f)
			{
				SetValNetwork(reverserDrvPortId, networkReverserVal.Value);
			}
		}

		/// <summary>Установить позицию комбинированного крана из сети.</summary>
		public void SetCombineCockFromNetwork(byte position)
		{
			networkCombineCockPos = (byte)Mathf.Clamp((int)position, 0, 2);
			lastCombineCockPos = networkCombineCockPos.Value;
			if (combineCockPortId != null)
			{
				float raw = networkCombineCockPos.Value == 0
					? 0f
					: (networkCombineCockPos.Value == 1 ? 0.5f : 1f);
				if (Te3Net.IsAuthority)
				{
					// На хосте SetVal работает: двигаем и сам порт, чтобы
					// физическая ручка и CombineCockPosition() совпали.
					if (Mathf.Abs(GetVal(combineCockPortId) - raw) > 0.01f)
					{
						SetVal(combineCockPortId, raw);
						lastCombineCockPos = networkCombineCockPos.Value;
					}
				}
				else if (Mathf.Abs(GetVal(combineCockPortId) - raw) > 0.01f)
				{
					// На клиенте SetVal молчит — пишем порт напрямую.
					SetValNetwork(combineCockPortId, raw);
				}
			}
		}

		/// <summary>Очистить сетевые переопределения (вернуться к локальным портам).</summary>
		public void ClearNetworkOverrides()
		{
			pendingCabButtons.Clear();
			networkCranePos = null;
			networkReverserVal = null;
			networkCombineCockPos = null;
			networkEqualizingReservoir = null;
			networkBrakeCylinder = null;
			networkGaugeMR = networkGaugeER = networkGaugeBP = networkGaugeBC = null;
			gaugeMrHandoff = gaugeErHandoff = gaugeBpHandoff = gaugeBcHandoff = default;
			reportedGaugeSources = -1;
			nextGaugeTargetTrace = 0f;
			networkCooling = null;
		}

		private readonly Queue<(Te3CabCommand command, string port, bool pressed, uint sequence)> pendingCabButtons =
			new Queue<(Te3CabCommand, string, bool, uint)>();
		private int lastCabButtonFrame = -1;

		public bool QueueCabButton(Te3CabCommand command, bool pressed, uint sequence)
		{
			if (!Te3Net.IsAuthority || !ValveActive)
				return false;
			string port;
			switch (command)
			{
				case Te3CabCommand.AcknowledgeVigilance: port = "RB1.EXT_IN"; break;
				case Te3CabCommand.StartSecondSection: port = start2SectionPortId; break;
				case Te3CabCommand.Movement: port = "Dvizenie.EXT_IN"; break;
				default: return false;
			}
			if (port == null || !fPorts.ContainsKey(port))
				return false;
			pendingCabButtons.Enqueue((command, port, pressed, sequence));
			return true;
		}

		public bool ApplyCabPosition(Te3CabCommand command, byte position)
		{
			if (!Te3Net.IsAuthority || !ValveActive)
				return false;
			switch (command)
			{
				case Te3CabCommand.CombineCock when position <= 2:
					SetCombineCockFromNetwork(position);
					return true;
				case Te3CabCommand.TrainBrake when position < STATE_COUNT && trainBrakePortId != null:
					SetVal(trainBrakePortId, position / TRAIN_BRAKE_SCALE);
					state = position;
					return true;
				case Te3CabCommand.Reverser when position <= 2 && reverserDrvPortId != null:
					var handle = DetachableHandle.Find(car, DetachableHandle.Kind.Reverser);
					if (handle != null && !handle.Installed && position != 1)
						return false;
					SetVal(reverserDrvPortId, position * 0.5f);
					return true;
				default:
					return false;
			}
		}

		// На клиенте физический порт реверсора ведёт базовый Multiplayer,
		// поэтому сетевое значение используем как память положения: после
		// перезагрузки интерьера рычаг встанет туда, где его оставил хост.
		private void ApplyNetworkReverser()
		{
			if (Te3Net.IsAuthority || !networkReverserVal.HasValue)
			{
				return;
			}
			reverserMemory = networkReverserVal.Value;
			reverserMemoryKnown = true;
		}

		// Экстренное положение комбинированного
		// крана или срыв ЭПК на ЛЮБОЙ другой
		// секции тепловоза. Пока истина —
		// мастер не заряжает трубу, даже
		// если его собственный кран в
		// поездном (проверено
		// в игре 04.12.2026).
		private bool ConsistEmergencyVent()
		{
			consistEmergencySource = null;
			// Своя секция проверяется первой: CombineCockAtEmergency
			// обновляется в этом же FixedUpdate, и при аварии на ведущей
			// секции ConsistEmergencyVent обязан вернуть true, даже если
			// ведомых секций нет вовсе.
			if (Te3Net.LocomotiveHasOwner(car) && (CombineCockAtEmergency || EpkVentOpen))
			{
				consistEmergencySource = this;
				return true;
			}
			if (car == null || car.trainset == null || car.trainset.cars == null)
			{
				return false;
			}
			for (int i = 0; i < car.trainset.cars.Count; i++)
			{
				TrainCar other = car.trainset.cars[i];
				if (other == null || other == car)
				{
					continue;
				}
				TE3_395_Behavior valve = Te3Sections.Behavior(other);
				if (valve == null || !valve.ValveActive || !Te3Net.LocomotiveHasOwner(other) || bs.brakeset == null
					|| valve.bs.brakeset != bs.brakeset)
				{
					continue;
				}
				if (valve.CombineCockAtEmergency || valve.EpkVentOpen)
				{
					consistEmergencySource = valve;
					return true;
				}
			}
			return false;
		}

		private static string CombineCockLabel(int pos)
		{
			if (pos == 0)
			{
				return "вправо — экстренное (ТМ к атмосфере)";
			}
			return pos == 2
				? "влево — двойная тяга (КМ отрезана от ТМ)"
				: "вверх — поездное (КМ сообщена с ТМ)";
		}

		// Позиция ручки крана 395 по номеру щелчка в префабе
		// (I, II, III, IV, V, VA, VI).
		private static string StateName(int state)
		{
			switch (state)
			{
				case 0: return "I (зарядка и отпуск)";
				case 1: return "II (поездное)";
				case 2: return "III (перекрыша без питания)";
				case 3: return "IV (перекрыша с питанием)";
				case 4: return "V (служебное)";
				case 5: return "VA (служебное медленное)";
				case 6: return "VI (экстренное)";
				default: return state.ToString();
			}
		}

		private void FixedUpdate()
		{
			if (!isInitialized || bs == null)
			{
				if (!silentGateLogged)
				{
					silentGateLogged = true;
					Log("FixedUpdate ВЫХОД: isInitialized=" + isInitialized + " bs=" + (bs != null));
				}
				return;
			}

			float dt = Time.fixedDeltaTime;
			if (pendingCabButtons.Count > 0 && lastCabButtonFrame != Time.frameCount)
			{
				lastCabButtonFrame = Time.frameCount;
				var button = pendingCabButtons.Dequeue();
				SetVal(button.port, button.pressed ? 1f : 0f);
				TE3Log.WriteFile("MP-COMMAND", $"host [{car.ID}] {button.command} seq={button.sequence} применено={button.pressed}");
			}
			cabSimulationInputs.Clear();
			remoteThrottle = null;
			remoteReverser = null;

			// Паспортный патч префаба: работает при любом OwnTraction и на
			// любом пире (идемпотентный). Ретраи, пока sim не поднимется.
			// Раньше патч вызывался только из Calibrate своей тяги и при
			// выключенной своей тяге не выполнялся вообще.
			if (!cclPatchDone && Time.time >= cclPatchNextTry)
			{
				cclPatchNextTry = Time.time + 5f;
				try
				{
					cclPatchDone = CclPassportPatch.Apply(car, traction);
				}
				catch (Exception ex)
				{
					cclPatchNextTry = Time.time + 15f;
					TE3Log.Write("ТЯГА", "паспортный патч не встал: "
						+ ex.GetType().Name);
				}
			}

			bool hasLocomotiveOwner = Te3Net.LocomotiveHasOwner(car);

			// Роль секции (ведущая А или вторая Б) выясняем до гейта: гейт
			// решает по ней, какие команды разрешены и куда переносить пуск.
			// Иначе роль отставала бы на кадр, и на первых кадрах после
			// загрузки вторая секция успевала бы пройти пуск как ведущая.
			UpdateSmeRole();
			UpdateCommandSource();

			// Передача команд дросселя с ведущей на ведомую — нужна ВСЕГДА,
			// и при OwnTraction=true (своя модель), и при OwnTraction=false
			// (ванильная цепь). Без этого ведомая секция не получает команду
			// регулятора и не тянет.
			if (Te3Net.LocomotiveCanUseTraction(car))
			{
				ForwardLeaderCommands();
			}
			else
			{
				CutTractionForCoasting();
			}
			if (hasLocomotiveOwner)
			{
				KeepReverser();
			}
			ApplyNetworkReverser();

			// Диагностика дросселя: фиксируем изменение throttle.EXT_IN,
			// чтобы видеть, кто его обнуляет (ЭПК, ЭПЛ, санкция, MU).
			if (throttleDrvPortId != null)
			{
				float throttleNow = GetVal(throttleDrvPortId);
				if (Mathf.Abs(throttleNow - lastThrottleLogged) > 0.01f)
				{
					lastThrottleLogged = throttleNow;
					TE3Log.Write("ДРОССЕЛЬ", "throttle.EXT_IN=" + throttleNow.ToString("F3")
						+ " секция=" + Te3Sections.Name(car)
						+ " роль=" + (isLeadingSection ? "А" : "Б")
						+ " игрок_в=" + (car == PlayerManager.Car ? "ЭТАЯ" : "чужую")
						+ " рев=" + (reverserDrvPortId != null ? GetVal(reverserDrvPortId).ToString("F2") : "-"));
				}
			}

			// Цепочка разрешений. Гасим пуск и насос до того, как что-либо
			// прочитает их состояние, иначе за один кадр пройдёт запрещённый
			// пуск заглушенного дизеля.
			if (hasLocomotiveOwner && Te3Net.IsAuthority)
			{
				GateMachineControls();
				ApplyFuelCutoff();
			}
			else
			{
				ReleaseRelayedStarter();
			}

			// Положение крана 395 из ручки поездного тормоза.
			state = Mathf.Clamp(Mathf.RoundToInt(GetVal(trainBrakePortId) * TRAIN_BRAKE_SCALE), 0, STATE_COUNT - 1);
			// Клиент физику не считает, но приборы и звук крана должны
			// показывать положение, которое держит хост.
			if (!Te3Net.IsAuthority && trainBrakePortId == null && networkCranePos.HasValue)
			{
				state = Mathf.Clamp((int)networkCranePos.Value, 0, STATE_COUNT - 1);
			}

			// Комбинированный кран этой секции (CombineCockPosition).
			// Смену положения логируем: строка на старте показывает, в
			// каком положении ручка стоит при спауне, дальше — каждый
			// перевод машинистом.
			int combineCockPos = CombineCockPosition();
			// Если хост сам перевёл свою ручку, сетевое переопределение
			// от чужого игрока больше не актуально. Без порта (секция без
			// крана 114) переопределение не трогаем — иначе оно снимется
			// на первом же кадре.
			if (Te3Net.IsAuthority && networkCombineCockPos.HasValue
				&& !string.IsNullOrEmpty(combineCockPortId)
				&& combineCockPos != networkCombineCockPos.Value)
			{
				networkCombineCockPos = null;
			}
			byte effectiveCock = GetCombineCockPosition();
			CombineCockDoubleTraction = (effectiveCock == 2);
			CombineCockAtEmergency = hasLocomotiveOwner && effectiveCock == 0;
			bs.trainBrakeCutout = CutoutOpen && effectiveCock == 1;
			if (combineCockPos != lastCombineCockPos || combineCockMoved != lastCombineCockMovedLogged)
			{
				string cockDetail;
				if (string.IsNullOrEmpty(combineCockPortId))
				{
					cockDetail = " (порт Combine367.EXT_IN не найден)";
				}
				else if (!combineCockMoved)
				{
					cockDetail = " (спаун: ручка не переводилась, EXT_IN="
						+ GetVal(combineCockPortId).ToString("F2") + ")";
				}
				else
				{
					cockDetail = " (EXT_IN=" + GetVal(combineCockPortId).ToString("F2") + ")";
				}
				TE3Log.Write("STATE", "Комбинированный кран: " + CombineCockLabel(combineCockPos) + cockDetail);
				int previousCombineCockPos = lastCombineCockPos;
				lastCombineCockPos = combineCockPos;
				lastCombineCockMovedLogged = combineCockMoved;
				if (combineCockPos == 2)
				{
					TE3Log.Write("PNEU", "комбинированный кран в положении двойной тяга — секция отсечена от управления ТМ");
				}
				else if (previousCombineCockPos == 2)
				{
					TE3Log.Write("PNEU", "комбинированный кран переведён из двойной тяги — секция снова может управлять ТМ");
				}

				// Сетевая синхронизация комбинированного крана: клиент шлёт позицию хосту.
				// Управлять краном в чужой кабине нельзя — пакет уйдёт только
				// из той секции, где локальный игрок является владельцем.
				// SetCombineCockFromNetwork уже отметил применённое положение.
				if (combineCockPos != previousCombineCockPos && Te3Net.MultiplayerActive && Te3Net.IsClient
					&& Te3Net.HandleAdapter != null && car == PlayerManager.Car)
				{
					try
					{
						Te3Net.HandleAdapter.SendCombineCock(car, (byte)combineCockPos);
					}
					catch (Exception ex)
					{
						TE3Log.Write("MP", "ошибка отправки комбинированного крана: " + ex);
					}
				}
			}

			// Клиент физику не считает: трубу, цилиндры и ГР ведёт хост,
			// значения приходят по сети (MP синхронизирует BrakeSystem и
			// порты). Локальный просчёт дрался бы с сетевым — магистраль
			// дёргалась, тормоза срабатывали/не срабатывали "сами".
			// Клиент только догоняет визуал приборов за наблюдаемой трубой.
			if (!Te3Net.IsAuthority)
			{
				MirrorClientGauges(dt);
				PushBrakeGauges(bs.mainReservoirPressure, visualTC_Loco, dt);
				TraceMpBrakeGauges(false);
				UpdateTraction();
				return;
			}

			// Главный резервуар.
			//
			// Регулятор давления КТ-6 не останавливает компрессор, а сбрасывает
			// его в холостой режим: над diaphragm всасывающих клапанов появляется
			// воздух из ГР, клапаны приоткрываются, и компрессор почти не качает.
			// Поэтому порога два, а не один. Настоящий тепловоз так и работает:
			// компрессор гудит постоянно, но воздух идёт только когда давление
			// просело.
			float mainReservoir = bs.mainReservoirPressure;
			float mr = mainReservoir;
			bool engineOn = GetVal("de.ENGINE_ON") > 0.5f;
			float rpmNormalized = GetVal("de.RPM_NORMALIZED");
			if (engineOn)
			{
				if (mr <= CompressorLoadBar)
				{
					isCompressorRunning = true;
				}
				else if (mr >= CompressorUnloadBar)
				{
					isCompressorRunning = false;
				}
			}
			else
			{
				isCompressorRunning = false;
			}
			if (isCompressorRunning)
			{
				// КТ-6 даёт около 5,5 м3/мин свободного воздуха, ГР секции —
				// 2000 л (это же стоит в compressor.MAIN_RES_VOLUME). Отсюда
				// dP/dt около 0,05-0,10 бар/с: полный цикл с 1 до 8,5 бар
				// уходит примерно на две с половиной минуты, как и в жизни.
				mr += Mathf.Lerp(CompressorChargeBarPerSecIdle, CompressorChargeBarPerSecMax, rpmNormalized) * dt;
			}
			else if (engineOn)
			{
				// Холостой режим компрессора: он всё равно крутится и немного
				// подъедает воздух на утечку через неполное прилегание.
				mr -= CompressorIdleLeakBarPerSec * dt;
			}
			float horn = GetVal(hornPortId);
			if (horn > 0.1f)
			{
				mr -= 0.05f * dt * horn;
			}
			mr -= 0.001f * dt;

			int blowdowns = 0;
			for (int i = 0; i < BlowdownPortIds.Length; i++)
			{
				if (GetVal(BlowdownPortIds[i]) > 0.5f)
				{
					blowdowns++;
				}
			}
			if (blowdowns > 0 && mr > 1f)
			{
				mr -= 0.15f * blowdowns * dt;
			}

			// Рабочий кран регулирует давление в точке своего подключения к ТМ.
			TE3_395_Behavior master = PneumaticMaster();
			bool iAmPneumaticMaster = (master == this);
			// В двойной тяге местный 395 отсечён. ТЦ реагируют на
			// давление в участке магистрали этой секции.
			//
			// Положения ручки крана 395 по Инструкции по автотормозам РЖД:
			//   I  — Отпуск и зарядка: ПМ напрямую соединяется с ТМ для быстрого
			//        наполнения и отпуска тормозов.
			//   II — Поездное (с поддержанием давления): поддерживается зарядное
			//        давление в ТМ и УР, избыточное сбрасывается стабилизатором.
			//   III — Перекрыша без питания ТМ: ГР отсечён, воздух из УР
			//         может уйти в ТМ через обратный клапан.
			//   IV — Перекрыша с питанием ТМ: утечки в ТМ восполняются из ПМ.
			//   V — Служебное торможение: воздух из УР выпускается в атмосферу
			//        темпом служебного торможения (через калиброванное отверстие 2,3 мм).
			//   VA — Служебное торможение длинносоставных: более медленная
			//        разрядка УР (~0,5 кгс/см² за 15–20 сек).
			//   VI — Экстренное торможение: ТМ, УР и полости максимально быстро
			//        разряжаются в атмосферу.
			if (!CombineCockDoubleTraction)
			{
				switch (state)
				{
					case 0: // I — ускоренная зарядка УР из главного резервуара.
						virtualER = ChargeEqualizingReservoir(virtualER, mr, TE3BrakeWave.MaxGaugePressure,
							ER_FILL_RELEASE * dt);
						break;
					case 1: // II — Поездное с поддержанием давления
						virtualER = virtualER > NOMINAL_PIPE
							? Mathf.MoveTowards(virtualER, NOMINAL_PIPE, TE3BrakeWave.StabilizerRate * dt)
							: ChargeEqualizingReservoir(virtualER, mr, NOMINAL_PIPE, ER_FILL_RUNNING * dt);
						break;
					case 2: // III — соединение УР с местной ТМ через обратный клапан.
						if (iAmPneumaticMaster)
							virtualER = TE3BrakeWave.SupplyPipeFromEqualizingReservoir(bs, virtualER, dt);
						break;
					case 3: // IV — Перекрыша С питанием ТМ: УР держится практически
						// постоянно, утечки ТМ восполняются из ГР (см. питание
						// утечек ниже, IV_LEAK_FEED_RATE).
						break;
					case 4: // V — Служебное торможение: 1 кгс/см² за 4–6 с по каналу Ø2,3 мм.
						virtualER = Mathf.MoveTowards(virtualER, 0f, ER_DRAIN_SERVICE * dt);
						break;
					case 5: // VA — Служебное торможение МЕДЛЕННЫМ темпом (длинносоставные):
						// 0,5 кгс/см² за 15–20 с по каналу ×0,75 мм.
						virtualER = Mathf.MoveTowards(virtualER, 0f, ER_DRAIN_SERVICE_SLOW * dt);
						break;
					case 6: // VI — Экстренное торможение: УР 5→1 не более 15 с.
						virtualER = Mathf.MoveTowards(virtualER, 0f, ER_DRAIN_EMERGENCY * dt);
						break;
				}
				virtualER = Mathf.Clamp(virtualER, 0f, TE3BrakeWave.MaxGaugePressure);
			}

			bool consistEmergency = ConsistEmergencyVent();
			if (consistEmergency != consistEmergencyLogged)
			{
				consistEmergencyLogged = consistEmergency;
				TE3Log.Write("PNEU", consistEmergency
					? "авария состава, разрядка ТМ на " + Te3Sections.Name(consistEmergencySource?.car)
					: "авария состава снята: ТМ снова под управлением крана 395");
			}

			float pipeBefore = TE3BrakeWave.GetUnsmoothed(bs);
			bool stabilizing = iAmPneumaticMaster && !consistEmergency
				&& state == 1 && virtualER > NOMINAL_PIPE + 0.0001f;
			if (iAmPneumaticMaster)
			{
				TE3BrakeWave.SetController(bs, this);
				if (TE3Log.Verbose)
					TE3BrakeWave.TraceBrakeStep(bs, state, consistEmergency);
			}
			if (hasLocomotiveOwner && (CombineCockAtEmergency || EpkVentOpen))
			{
				TE3BrakeWave.Regulate(bs, 1f, 0f, PIPE_DROP_EMERGENCY, dt);
			}
			else if (iAmPneumaticMaster && !consistEmergency && state != 2)
			{
				float target = state == 6 ? TE3BrakeWave.Atmosphere
					: (state == 0 ? Mathf.Max(NOMINAL_PIPE, virtualER) : virtualER) + TE3BrakeWave.Atmosphere;
				float chargeRate = state == 0 ? PIPE_FILL_RELEASE : state == 3 ? IV_LEAK_FEED_RATE : 0.5f;
				if (target > pipeBefore)
				{
					target = Mathf.Max(pipeBefore, Mathf.Min(target, mr));
				}
				float rise = TE3BrakeWave.Regulate(bs, target, chargeRate,
					state == 0 ? 0f : state == 6 ? PIPE_DROP_EMERGENCY : 0.4f, dt, stabilizing);
				if (rise > 0f && bs.mainResVolume > 0f)
					mr -= rise * TE3BrakeWave.PipeVolume(bs.brakeset) / bs.mainResVolume * 0.1f;
			}

			float pipeNow = TE3BrakeWave.GetUnsmoothed(bs);
			TraceBrakeLap(iAmPneumaticMaster, pipeNow, mr);
			float tmTarget = Mathf.Clamp(pipeNow - TE3BrakeWave.Atmosphere, 0f, TE3BrakeWave.MaxGaugePressure);
			visualTM = Mathf.MoveTowards(visualTM, tmTarget, 1.5f * dt);

			// Кран 254 питает цилиндры рабочей пары. Все остальные секции
			// и вагоны тормозят по давлению на своём участке ТМ.
			float indBrake = 0f;
			if (master != null && master.Cocks254Open)
			{
				master.RefreshPowerGroup();
				if (iAmPneumaticMaster || master.powerGroupCache.Contains(car))
					indBrake = master.GetVal(master.locoBrakePortId);
			}
			if (indBrake < 0.05f)
				indBrake = 0f;
			IndBrakeReleased = iAmPneumaticMaster && Cocks254Open && indBrake <= 0f;

			float pipeDrop = Mathf.Max(0f, TE3BrakeWave.LocomotiveBrakeReference(bs, pipeNow) - tmTarget);
			float tcFromPipe = pipeDrop >= 0.15f
				? Mathf.Clamp((pipeDrop - 0.1f) * 2.8f, 0f, maxCylinderPressure) : 0f;
			float previousTC = visualTC_Loco;
			float available = Mathf.Max(previousTC, mr - 1f);
			float targetTC = Mathf.Min(available, Mathf.Max(tcFromPipe, indBrake * maxCylinderPressure));
			visualTC_Loco = Mathf.MoveTowards(previousTC, targetTC, 1.5f * dt);
			tcRate = (visualTC_Loco - previousTC) / dt;
			if (visualTC_Loco > previousTC)
				mr -= (visualTC_Loco - previousTC) * 0.05f;
			bs.ForceCylinderPressure(visualTC_Loco + 1f);

			float finalMr = Mathf.Clamp(mr, 0f, 10f);
			// Важнейшее место. BrakeSystem ведёт давление от ДВУХ полей:
			// несглаженного mainReservoirPressureUnsmoothed, которое сам
			// интегрирует компрессором, и сглаженного mainReservoirPressure,
			// которое лишь догоняет несглаженное. Если писать только в
			// сглаженное, ванильная симуляция на следующем же шаге затирает
			// результат своим интегрированием — и накачка КТ-6 не видна вообще,
			// хотя код её считает. Поэтому задаём оба поля: так наша модель
			// становится единственным источником правды.
			ApplyMainReservoir(finalMr);
			PushGauges(finalMr, dt);
			TraceMpBrakeGauges(iAmPneumaticMaster);
			TraceOvercharge(iAmPneumaticMaster, consistEmergency, stabilizing, finalMr, pipeNow, combineCockPos);

			// Периодический срез пневматики — чтобы по одному логу было
			// видно, что реально делает труба: её давление (абс. шкала ДВ),
			// что показывает прибор, положение комбинированного крана,
			// кто мастер и вставлена ли 367.
			if (TE3Log.Verbose && Time.time - lastPneuLogTime >= 10f)
			{
				lastPneuLogTime = Time.time;
				float pipeAbs = TE3BrakeWave.GetUnsmoothed(bs);
				TE3Log.Write("PNEU", "[" + Te3Sections.Name(car) + "]"
					+ " труба=" + pipeAbs.ToString("F2") + " приборТМ=" + visualTM.ToString("F2")
					+ " УР=" + virtualER.ToString("F2") + " ТЦ=" + visualTC_Loco.ToString("F2")
					+ " ГР=" + finalMr.ToString("F2")
					+ " | кран395=" + state
					+ (stabilizing && (virtualER > NOMINAL_PIPE || pipeNow > NOMINAL_PIPE + TE3BrakeWave.Atmosphere)
						? " стабилизатор=сброс" : "")
					+ " комб=" + (combineCockPos == 0 ? "экстр" : (combineCockPos == 2 ? "двойн" : "поездн"))
					+ (combineCockMoved ? "" : "(спаун)")
					+ " мастер=" + (iAmPneumaticMaster ? "да" : "нет")
					+ " 367=" + (pneumaticMaster != null ? "вставлена" : "нет")
					+ " авария=" + (consistEmergency && consistEmergencySource != null
						? Te3Sections.Name(consistEmergencySource.car) : "нет")
					+ " приборы=" + (IsManometryOn() ? "вкл" : "выкл"));
			}
			UpdateTraction();
			// Паспортный ограничитель скорости (100 км/ч). Живёт отдельным
			// компонентом (Te3SpeedLimiter) и пишет тормозной момент в
			// tm.TORQUE_OUT. Вызов из UpdateSpeedLimiter() был потерян при
			// рефакторинге — лимитер не делал ничего; возвращаем на место.
			ApplySpeedLimiter();
		}

		private void TraceBrakeLap(bool master, float pipePressure, float mainReservoir)
		{
			if (!master || (state != 2 && state != 3))
			{
				lastLapTracePosition = -1;
				return;
			}
			if (state == lastLapTracePosition && Time.fixedTime < nextLapTrace)
				return;
			lastLapTracePosition = state;
			nextLapTrace = Time.fixedTime + 2f;
			TE3BrakeWave.LogPressureProfile(bs, "BRAKE-LAP", $"[{car.ID}] 395={StateName(state)}"
				+ $" УР={virtualER:F3} ТМ_у_крана={pipePressure - TE3BrakeWave.Atmosphere:F3}"
				+ $" ГР={mainReservoir - TE3BrakeWave.Atmosphere:F3}");
		}

		private void TraceOvercharge(bool master, bool emergency, bool stabilizing, float mainReservoir, float pipePressure,
			int combineCockPos)
		{
			if (!Te3Net.IsAuthority)
				return;
			bool occupied = PlayerManager.Car == car;
			bool relevant = (master || occupied) && state <= 1;
			bool overcharged = virtualER > NOMINAL_PIPE + 0.0001f
				|| pipePressure > NOMINAL_PIPE + TE3BrakeWave.Atmosphere + 0.0001f;
			bool active = relevant && (state == 0 || overcharged);
			bool transitioned = state != overchargeProbePosition;
			bool starting = active && !overchargeProbeActive;
			if (starting || transitioned)
				overchargeProbeTransitionTime = Time.fixedTime;

			// A transition out of I is useful even if the reservoir never overcharged.
			bool endOfCharge = relevant && state == 1 && overchargeProbePosition == 0;
			bool ending = overchargeProbeActive && !active;
			bool reachedNominal = ending && state == 1 && master && !emergency
				&& Mathf.Abs(virtualER - NOMINAL_PIPE) <= 0.01f
				&& Mathf.Abs(pipePressure - TE3BrakeWave.Atmosphere - NOMINAL_PIPE) <= 0.01f;
			overchargeProbeActive = active;
			overchargeProbePosition = state;
			if (!(active || endOfCharge || ending)
				|| (!transitioned && !starting && !ending && Time.fixedTime < nextOverchargeProbeTime))
				return;

			nextOverchargeProbeTime = Time.fixedTime + 2f;
			string position = StateName(state);
			string mode = Te3Net.MultiplayerActive ? "хост" : "соло";
			TE3BrakeWave.LogPressureProfile(bs, "OVERCHARGE",
				$"[{car.ID}#{car.GetInstanceID()}] {mode} 395={position} с_перехода={Time.fixedTime - overchargeProbeTransitionTime:F1}с"
				+ $" УР={virtualER:F3} ТМ_у_крана={pipePressure - TE3BrakeWave.Atmosphere:F3}"
				+ $" ТМ_прибор={visualTM:F3} ГР={mainReservoir - TE3BrakeWave.Atmosphere:F3}"
				+ $" мастер={master} блокировка_открыта={CutoutOpen} комб367={combineCockPos}"
				+ $" авария={emergency} стабилизатор_крана={stabilizing}"
				+ (reachedNominal ? " номинал_у_крана_достигнут" : ending ? " наблюдение_прервано" : ""));
		}

		private void TraceMpBrakeGauges(bool master)
		{
			if (!Te3Net.MultiplayerActive)
				return;
			float now = Time.unscaledTime;
			bool positionChanged = lastMpGaugePosition != state;
			if (!positionChanged && now < nextMpGaugeLogTime)
				return;
			lastMpGaugePosition = state;
			nextMpGaugeLogTime = now + 1f;
			float atmosphere = TE3BrakeWave.Atmosphere;
			string side = Te3Net.IsAuthority ? "host" : "client";
			string summary = $"[{car.ID}] {side} master={master} 395={state} 367={GetCombineCockPosition()}"
				+ $" 395_порт={GetVal(trainBrakePortId):F3} реверсор={GetReverserValue():F3}"
				+ $" ГР={bs.mainReservoirPressure - atmosphere:F3} УР={virtualER:F3}"
				+ $" ТМ_местное={TE3BrakeWave.GetUnsmoothed(bs) - atmosphere:F3}"
				+ $" ТМ_общее={bs.brakeset?.pipePressure - atmosphere:F3} ТЦ={bs.brakeCylinderPressure - atmosphere:F3}";
			TE3Log.WriteFile("MP-GAUGES", summary
				+ $" приборы={IsManometryOn()} стрелки(ГР/УР/ТМ/ТЦ)="
				+ $"{GetVal(grezPortId):F3}/{GetVal(urPortId):F3}/{GetVal(tmPortId):F3}/{GetVal(tcPortId):F3}"
				+ (Te3Net.IsClient ? $" цели={GaugeLogValue(networkGaugeMR)}/{GaugeLogValue(networkGaugeER)}"
					+ $"/{GaugeLogValue(networkGaugeBP)}/{GaugeLogValue(networkGaugeBC)}" : ""));
			if (master && (positionChanged || now >= nextMpBrakeProfileTime))
			{
				nextMpBrakeProfileTime = now + 2f;
				TE3BrakeWave.LogPressureProfile(bs, "MP-BRAKE-TRAIN", summary);
			}
		}

		private static string GaugeLogValue(float? value) => value?.ToString("F3") ?? "-";

		// ------------------------------------------------------------------
		// Звук в кадре
		// ------------------------------------------------------------------

		private void Update()
		{
			if (!isInitialized)
			{
				return;
			}
			float deltaTime = Time.deltaTime;

			if (state != lastState)
			{
				// Сырое значение порта и номер щелчка — чтобы проверка
				// мапинга позиций была однозначной по логу.
				float rawBrake = trainBrakePortId != null ? GetVal(trainBrakePortId) : -1f;
				TE3Log.Write("STATE", "Кран 395: было " + StateName(lastState) + " -> стало "
					+ StateName(state) + " | щелчок " + state + " порт=" + rawBrake.ToString("F3"));
				if (soundsEnabled && click395Source != null && TE3AudioManager.click395Clip != null)
				{
					click395Source.pitch = Random.Range(0.9f, 1.1f);
					click395Source.PlayOneShot(TE3AudioManager.click395Clip, soundVolume);
				}
				else if (soundsEnabled)
				{
					TE3Log.Write("AUDIO", "Щелчок 395 пропущен: звуки вкл=" + soundsEnabled
						+ " источник=" + (click395Source != null) + " клип=" + (TE3AudioManager.click395Clip != null));
				}
				lastState = state;
			}

			int indState = Mathf.Clamp(Mathf.RoundToInt(GetVal(locoBrakePortId) * LOCO_BRAKE_SCALE), 0, LOCO_BRAKE_NOTCHES - 1);
			if (indState != lastIndState)
			{
				TE3Log.Write("STATE", "Кран 254: было " + lastIndState + " -> стало " + indState
					+ " (порт " + locoBrakePortId + "=" + GetVal(locoBrakePortId).ToString("F3") + ")");
				if (soundsEnabled && click254Source != null && TE3AudioManager.click254Clip != null)
				{
					click254Source.pitch = Random.Range(0.95f, 1.05f);
					click254Source.PlayOneShot(TE3AudioManager.click254Clip, soundVolume * 0.8f);
				}
				else if (soundsEnabled)
				{
					TE3Log.Write("AUDIO", "Щелчок 254 пропущен: источник=" + (click254Source != null)
						+ " клип=" + (TE3AudioManager.click254Clip != null));
				}
				lastIndState = indState;
			}

			smoothTcRate = Mathf.Lerp(smoothTcRate, tcRate, deltaTime * 10f);

			// Зарядка цилиндров при 254.
			if (soundsEnabled && airCharge254Source != null)
			{
				if (smoothTcRate > 0.05f && TE3AudioManager.charge395Clip != null)
				{
					if (airCharge254Source.clip == null)
					{
						airCharge254Source.clip = TE3AudioManager.charge395Clip;
					}
					if (!airCharge254Source.isPlaying)
					{
						airCharge254Source.Play();
					}
					airCharge254Source.volume = Mathf.Clamp01(smoothTcRate * 0.4f * soundVolume);
					airCharge254Source.pitch = 1.3f;
				}
				else
				{
					airCharge254Source.volume = Mathf.MoveTowards(airCharge254Source.volume, 0f, deltaTime * 5f);
					if (airCharge254Source.volume <= 0.01f)
					{
						airCharge254Source.volume = 0f;
						airCharge254Source.Stop();
					}
				}
			}

			// Отпускание цилиндров при 254.
			if (soundsEnabled && airRelease254Source != null)
			{
				if (smoothTcRate < -0.05f && TE3AudioManager.hiss395Clip != null)
				{
					if (airRelease254Source.clip == null)
					{
						airRelease254Source.clip = TE3AudioManager.hiss395Clip;
					}
					if (!airRelease254Source.isPlaying)
					{
						airRelease254Source.Play();
					}
					airRelease254Source.volume = Mathf.Clamp01(Mathf.Abs(smoothTcRate) * 0.5f * soundVolume);
					airRelease254Source.pitch = 1.4f;
				}
				else
				{
					airRelease254Source.volume = Mathf.MoveTowards(airRelease254Source.volume, 0f, deltaTime * 5f);
					if (airRelease254Source.volume <= 0.01f)
					{
						airRelease254Source.volume = 0f;
						airRelease254Source.Stop();
					}
				}
			}

			bool cutoutOpen = CanControlBrakePipe;

			// Свист выпуска из ТМ/УР при сбросе давления.
			if (soundsEnabled && hiss395Source != null)
			{
				float hissVolume = 0f;
				if (cutoutOpen)
				{
					if (state == 4)
					{
						hissVolume = 0.3f;
					}
					else if (state == 5)
					{
						hissVolume = 0.7f;
					}
					else if (state == 6)
					{
						hissVolume = 1f;
					}
				}
				if (hissVolume > 0.01f && TE3AudioManager.hiss395Clip != null)
				{
					if (hiss395Source.clip == null)
					{
						hiss395Source.clip = TE3AudioManager.hiss395Clip;
					}
					if (!hiss395Source.isPlaying)
					{
						hiss395Source.Play();
					}
					hiss395Source.volume = Mathf.MoveTowards(hiss395Source.volume, hissVolume * soundVolume, deltaTime * 5f);
					hiss395Source.pitch = (state == 6) ? 1.08f : 1f;
				}
				else
				{
					if (hiss395Source.isPlaying)
					{
						hiss395Source.Stop();
					}
				}
			}

			// Зарядка ТМ/УР из ГР.
			if (soundsEnabled && charge395Source != null)
			{
				float chargeVolume = 0f;
				if (cutoutOpen)
				{
					if (state == 0)
					{
						chargeVolume = 1f;
					}
					else if (state == 1 && visualTM < 5.19f)
					{
						chargeVolume = 0.65f;
					}
				}
				if (chargeVolume > 0.01f && TE3AudioManager.charge395Clip != null)
				{
					if (charge395Source.clip == null)
					{
						charge395Source.clip = TE3AudioManager.charge395Clip;
					}
					if (!charge395Source.isPlaying)
					{
						charge395Source.Play();
					}
					charge395Source.volume = Mathf.MoveTowards(charge395Source.volume, chargeVolume * soundVolume, deltaTime * 3f);
				}
				else
				{
					charge395Source.Stop();
				}
			}

			// Компрессор.
			if (soundsEnabled && compressorSource != null)
			{
				if (isCompressorRunning && TE3AudioManager.compressorClip != null)
				{
					if (!wasCompressorRunning)
					{
						wasCompressorRunning = true;
						TE3Log.Write("AUDIO", "Компрессор пошёл, ПМ="
							+ (bs != null ? bs.mainReservoirPressure : 0f).ToString("F2")
							+ " бар, гейт запуска=" + CompressorGate().ToString("F2"));
					}
					if (compressorSource.clip == null)
					{
						compressorSource.clip = TE3AudioManager.compressorClip;
					}
					if (!compressorSource.isPlaying)
					{
						compressorSource.Play();
					}
					// Компрессор слышно хорошо: уставка 0,7 вместо прежних 0,3.
					// По мере наполнения ПМ компрессер выходит из-под нагрузки
					// и звук глушеет, а на пустой магистрали воет вовсю.
					float mrNow = bs != null ? bs.mainReservoirPressure : 0f;
					float work = Mathf.InverseLerp(4f, 8.5f, mrNow);
					// Гейт запуска. До отметки 11,20 с от нажатия кнопки
					// компрессор молчит, дальше идёт по обычной логике
					// давления. Множитель общий со слоями звука работы.
					float target = CompressorVolume * Mathf.Lerp(1f, 0.6f, work) * soundVolume
						* CompressorGate();
					if (!compressorOriginalLogged)
					{
						compressorOriginalLogged = true;
						TE3Log.Write("AUDIO", "Компрессор под гейтом запуска. ИСХОДНАЯ ФОРМУЛА (для возврата): "
							+ "CompressorVolume=" + CompressorVolume.ToString("F3")
							+ " * Лерп(1.0;0.6 по ПМ 4..8.5 бар) * soundVolume=" + soundVolume.ToString("F3")
							+ ", подъём/спуск 3.0/с, отметка " + TE3EngineSoundGate.RunSoundAt.ToString("F2") + " с");
					}
					compressorSource.volume = Mathf.MoveTowards(compressorSource.volume, target, deltaTime * 3f);
					compressorSource.pitch = 0.9f + GetVal("de.RPM_NORMALIZED") * 0.25f;
				}
				else
				{
					wasCompressorRunning = false;
					compressorSource.volume = Mathf.MoveTowards(compressorSource.volume, 0f, deltaTime * 3f);
					if (compressorSource.volume <= 0.01f)
					{
						compressorSource.Stop();
					}
				}
			}

			// Компрессор притих — полезно видеть в логе рядом с замером.
			if (wasCompressorRunning && !isCompressorRunning)
			{
				TE3Log.Write("AUDIO", "Компрессор остановился, ПМ="
					+ (bs != null ? bs.mainReservoirPressure : 0f).ToString("F2") + " бар");
			}

			// Продувка (на М62 это produv1..4 + BlowdownVFX1..4; на ТЭ-3 портов нет).
			if (blowdownInitialized)
			{
				float mainReservoirPressure = bs != null ? bs.mainReservoirPressure : 0f;
				float pressureNorm = Mathf.Clamp01((mainReservoirPressure - 1f) / 7.5f);
				for (int i = 0; i < blowdownVFX.Length; i++)
				{
					if (blowdownVFX[i] == null || blowdownAudio[i] == null)
					{
						continue;
					}
					bool open = GetVal(BlowdownPortIds[i]) > 0.5f && mainReservoirPressure > 1.05f;
					if (open)
					{
						blowdownTimers[i] += deltaTime;
						if (!blowdownVFX[i].isPlaying)
						{
							blowdownVFX[i].Play();
						}
						if (soundsEnabled && !blowdownAudio[i].isPlaying)
						{
							blowdownAudio[i].Play();
						}
						blowdownAudio[i].volume = Mathf.Clamp01(pressureNorm * 2f * soundVolume);
						ParticleSystem.MainModule main = blowdownVFX[i].main;
						main.startSpeed = Mathf.Lerp(2f, 20f, pressureNorm);
						main.startColor = new Color(1f, 1f, 1f, Mathf.Clamp01(1f - blowdownTimers[i] / 2.5f));
					}
					else
					{
						blowdownTimers[i] = 0f;
						if (blowdownVFX[i].isPlaying)
						{
							blowdownVFX[i].Stop();
						}
						if (blowdownAudio[i].isPlaying)
						{
							blowdownAudio[i].Stop();
						}
					}
				}
			}
		}

		// ------------------------------------------------------------------
		// Стрелки, ванильная пневматика и продувка
		// ------------------------------------------------------------------

		private void LateUpdate()
		{
			if (hudFeeder != null)
			{
				// Значения — каждый кадр, как у M62: счётчики и стрелки должны
				// идти плавно. А вот проверка, наш ли мы вагон, — раз в полсекунды:
				// HUDInterfacer там дергает интерьерные события, чаще нет смысла.
				hudFeeder.PushHudValues();
				// Подписку проверяем раз в полсекунды, и сделать это надо
				// обязательно: когда провайдер перестаёт быть готовым,
				// feeder сам себя отписывает, иначе он продолжит писать в
				// приборы и ронять их NullReferenceException каждый кадр.
				if (Time.time >= nextHudCheckTime)
				{
					nextHudCheckTime = Time.time + 0.5f;
					AttachHudHandlerOnce();
					hudFeeder.EnsureSubscribed(IsHudTargetCar());
				}
			}
			if (!isInitialized || bs == null)
			{
				if (!silentLateLogged)
				{
					silentLateLogged = true;
					Log("LateUpdate ВЫХОД: isInitialized=" + isInitialized + " bs=" + (bs != null));
				}
				return;
			}

			bool interiorLoaded = car != null && car.loadedInterior != null;
			bool interiorJustLoaded = interiorLoaded && !wasInteriorLoaded;
			if (interiorJustLoaded)
			{
				lastEradicateTime = 0f;
			}
			wasInteriorLoaded = interiorLoaded;

			// Сразу после (пере)загрузки интерьера и далее раз в секунду —
			// полный скан AudioSource каждый кадр слишком дорог.
			if (interiorJustLoaded || Time.time - lastEradicateTime >= 1f)
			{
				EradicateVanillaPneumatics();
				// Заодно вычищаем карты портов уничтоженных вагонов из
				// статического кэша (внутри свой троттлинг 5 с).
				SimPortReader.PruneDead();
				lastEradicateTime = Time.time;
			}

			if (!blowdownInitialized && car != null)
			{
				InitBlowdown();
			}
		}

		private void EradicateVanillaPneumatics()
		{
			if (car == null)
			{
				return;
			}
			audioSourceBuffer.Clear();
			car.GetComponentsInChildren<AudioSource>(true, audioSourceBuffer);
			KillAudioIfVanillaBrake(audioSourceBuffer);
			if (car.loadedInterior != null)
			{
				interiorAudioBuffer.Clear();
				car.loadedInterior.GetComponentsInChildren<AudioSource>(true, interiorAudioBuffer);
				KillAudioIfVanillaBrake(interiorAudioBuffer);
			}
		}

		private void KillAudioIfVanillaBrake(List<AudioSource> sources)
		{
			for (int i = 0; i < sources.Count; i++)
			{
				AudioSource audioSource = sources[i];
				if (audioSource == null || IsOurSource(audioSource))
				{
					continue;
				}
				string clipName = (audioSource.clip != null) ? audioSource.clip.name.ToLower() : "";
				string goName = audioSource.gameObject.name.ToLower();
				bool nameLooksLikeBrake = goName.Contains("brake") || goName.Contains("air") || goName.Contains("valve")
					|| goName.Contains("ind") || goName.Contains("exhaust") || goName.Contains("flow")
					|| goName.Contains("395") || goName.Contains("254") || goName.Contains("locobrake")
					|| goName.Contains("trainbrake") || goName.Contains("kran") || goName.Contains("367");
				bool clipLooksLikeBrake = clipName.Contains("brake") || clipName.Contains("air") || clipName.Contains("hiss")
					|| clipName.Contains("valve") || clipName.Contains("ind") || clipName.Contains("exhaust")
					|| clipName.Contains("flow") || clipName.Contains("notch") || clipName.Contains("lever")
					|| clipName.Contains("release");
				bool looksLikeBrake = (nameLooksLikeBrake || clipLooksLikeBrake)
					&& !clipName.Contains("squeal") && !goName.Contains("squeal")
					&& !clipName.Contains("shoe") && !goName.Contains("shoe")
					&& !clipName.Contains("slid") && !goName.Contains("slid")
					&& !clipName.Contains("horn") && !clipName.Contains("bell");
				if (looksLikeBrake)
				{
					audioSource.Stop();
					audioSource.volume = 0f;
					audioSource.mute = true;
					audioSource.maxDistance = 0.01f;
					audioSource.clip = null;
					audioSource.enabled = false;
				}
			}
		}

		private bool IsOurSource(AudioSource source)
		{
			if (source == compressorSource || source == click395Source || source == hiss395Source
				|| source == charge395Source || source == click254Source || source == airCharge254Source
				|| source == airRelease254Source)
			{
				return true;
			}
			for (int i = 0; i < blowdownAudio.Length; i++)
			{
				if (blowdownAudio[i] == source)
				{
					return true;
				}
			}
			return false;
		}

		private void InitBlowdown()
		{
			ParticleSystem[] systems = car.GetComponentsInChildren<ParticleSystem>(true);
			for (int i = 0; i < systems.Length; i++)
			{
				for (int s = 0; s < 4; s++)
				{
					if (systems[i].name == "BlowdownVFX" + (s + 1))
					{
						blowdownVFX[s] = systems[i];
					}
				}
			}
			for (int i = 0; i < blowdownVFX.Length; i++)
			{
				if (blowdownVFX[i] == null)
				{
					continue;
				}
				AudioSource source = blowdownVFX[i].gameObject.AddComponent<AudioSource>();
				source.spatialBlend = 1f;
				source.minDistance = 5f;
				source.maxDistance = 60f;
				source.loop = true;
				source.clip = TE3AudioManager.blowdownClip;
				blowdownAudio[i] = source;
			}
			blowdownInitialized = true;
		}

		// Клиентский визуал: физику ведёт хост, мы только догоняем стрелки
		// за наблюдаемой трубой. Ничего в bs/brakeset не пишем — иначе
		// локальный просчёт дерётся с сетевым (самопроизвольные тормоза).
		private static float ChargeEqualizingReservoir(float pressure, float mainReservoir, float limit, float increment)
		{
			float suppliedPressure = Mathf.Min(limit, mainReservoir - TE3BrakeWave.Atmosphere);
			return pressure < suppliedPressure ? Mathf.MoveTowards(pressure, suppliedPressure, increment) : pressure;
		}

		private void MirrorClientGauges(float dt)
		{
			float pipeNow = TE3BrakeWave.GetUnsmoothed(bs);
			float tmTarget = Mathf.Clamp(pipeNow - TE3BrakeWave.Atmosphere, 0f, TE3BrakeWave.MaxGaugePressure);
			visualTM = Mathf.MoveTowards(visualTM, tmTarget, 1.5f * dt);
			if (networkEqualizingReservoir.HasValue)
				virtualER = Mathf.MoveTowards(virtualER, networkEqualizingReservoir.Value, 1.5f * dt);
			float cylinder = Mathf.Max(0f, (networkBrakeCylinder ?? bs.brakeCylinderPressure) - 1f);
			float previousTC = visualTC_Loco;
			visualTC_Loco = Mathf.MoveTowards(visualTC_Loco, cylinder, 1.5f * dt);
			tcRate = dt > 0f ? (visualTC_Loco - previousTC) / dt : 0f;
		}

		// Манометры в кабине читают свои порты (Grez/UR/TM/TC.EXT_IN), поэтому
		// давления пишем в порты, а стрелки крутит уже сама игра.
		//
		// Гейт приборов: при выключенном питании приборов все манометры, кроме
		// УР, обесточены. УР — пневматический прибор и работает всегда, ГР,
		// ТМ, ТЦ и весь набор температур/давлений — электромеханические.
		// Сама модель при этом продолжает считать прогрев: выключили питание
		// приборов, а не дизель.
		// Манометры кабины в шкале кгс/см² (по инструкции РЖД):
		//   ГР  — 7.5..8.3 (регулятор компрессора КТ-6);
		//   УР  — = ТМ в поездном и перекрыше;
		//   ТМ  — зарядное 5.0..5.2;
		//   ТЦ  — полное служебное торможение 3.8..4.0.
		private void PushGauges(float mainReservoir, float dt)
		{
			PushBrakeGauges(mainReservoir, Mathf.Max(0f, bs.brakeCylinderPressure - 1f), dt);
			PushThermalGauges(mainReservoir, dt, IsManometryOn());
		}

		private void PushBrakeGauges(float mainReservoir, float cylinderPressure, float dt)
		{
			bool manometryOn = IsManometryOn();
			// Плавный ввод приборов под питание: общий множитель 0..1. Пока
			// Manometry_ON выключен, он равен нулю и все стрелки обесточены;
			// после включения набегает к 1 примерно за 1-2 секунды.
			manometryRamp = LowPass(manometryRamp, manometryOn ? 1f : 0f,
				ManometryRiseTau, dt);
			float ms = manometryRamp;
			float now = Time.unscaledTime;
			float? mr = FreshGaugeTarget(networkGaugeMR, gaugeMrAt, now);
			float? er = FreshGaugeTarget(networkGaugeER, gaugeErAt, now);
			float? bp = FreshGaugeTarget(networkGaugeBP, gaugeBpAt, now);
			float? bc = FreshGaugeTarget(networkGaugeBC, gaugeBcAt, now);
			WriteBrakeGauge(grezPortId, mainReservoir * ms, mr, ref gaugeMrHandoff, dt);
			// УР не гасим никогда.
			WriteBrakeGauge(urPortId, virtualER, er, ref gaugeErHandoff, dt);
			float pipeFallback = visualTM * ms;
			float cylinderFallback = cylinderPressure * ms;
			WriteBrakeGauge(tmPortId, pipeFallback, bp, ref gaugeBpHandoff, dt);
			WriteBrakeGauge(tcPortId, cylinderFallback, bc, ref gaugeBcHandoff, dt);
			if (Te3Net.IsClient && PlayerManager.Car == car)
				TraceGaugeTargets(mr, er, bp, bc, pipeFallback, cylinderFallback, now);
		}

		private static float? FreshGaugeTarget(float? pressure, float receivedAt, float now) =>
			now - receivedAt <= GaugePortMaxAge ? pressure : null;

		private void TraceGaugeTargets(float? mr, float? er, float? bp, float? bc,
			float pipeFallback, float cylinderFallback, float now)
		{
			int sources = (mr.HasValue ? 1 : 0) | (er.HasValue ? 2 : 0)
				| (bp.HasValue ? 4 : 0) | (bc.HasValue ? 8 : 0);
			float pipe = bp ?? pipeFallback;
			float cylinder = bc ?? cylinderFallback;
			bool sourceChanged = sources != reportedGaugeSources;
			if (!sourceChanged && (Time.unscaledTime < nextGaugeTargetTrace
				|| (Mathf.Abs(pipe - reportedGaugePipe) < 0.3f && Mathf.Abs(cylinder - reportedGaugeCylinder) < 0.3f)))
				return;
			reportedGaugeSources = sources;
			reportedGaugePipe = pipe;
			reportedGaugeCylinder = cylinder;
			nextGaugeTargetTrace = Time.unscaledTime + 0.25f;
			TE3Log.WriteFile("MP-GAUGE-TARGET", $"[{car.ID}]"
				+ $" ГР={(mr.HasValue ? "порт" : "резерв")} УР={(er.HasValue ? "порт" : "снимок")}"
				+ $" ТМ={pipe:F3}/{GetVal(tmPortId):F3}/{(bp.HasValue ? "порт" : "снимок")}"
				+ $" ТЦ={cylinder:F3}/{GetVal(tcPortId):F3}/{(bc.HasValue ? "порт" : "снимок")}"
				+ $" цели_после_смены(ТМ/ТЦ)={gaugeBpHandoff.LastTarget:F3}/{gaugeBcHandoff.LastTarget:F3}"
				+ $" возраст_порта_с(ГР/УР/ТМ/ТЦ)={GaugeAge(networkGaugeMR, gaugeMrAt, now)}/{GaugeAge(networkGaugeER, gaugeErAt, now)}"
				+ $"/{GaugeAge(networkGaugeBP, gaugeBpAt, now)}/{GaugeAge(networkGaugeBC, gaugeBcAt, now)}");
		}

		private static string GaugeAge(float? value, float receivedAt, float now) =>
			value.HasValue ? (now - receivedAt).ToString("F2") : "-";

		private void WriteBrakeGauge(string id, float fallback, float? networkTarget, ref BrakeGaugeHandoff handoff, float dt)
		{
			if (Te3Net.IsAuthority)
			{
				SetValNetwork(id, fallback);
				return;
			}
			if (id == null || !fPorts.TryGetValue(id, out FastPort gauge))
				return;
			float target = networkTarget ?? fallback;
			bool fromPort = networkTarget.HasValue;
			if (handoff.Initialized && handoff.FromPort != fromPort)
				handoff.Offset = handoff.LastTarget - target;
			else if (handoff.Offset != 0f)
				handoff.Offset = Mathf.Abs(handoff.Offset) < 0.001f ? 0f : LowPass(handoff.Offset, 0f, 0.10f, dt);
			handoff.Initialized = true;
			handoff.FromPort = fromPort;
			// После смены источника убираем только разницу между ними.
			// Новые показания продолжают влиять на стрелку с прежним темпом.
			target = handoff.LastTarget = Mathf.Max(0f, target + handoff.Offset);
			float current = gauge.Get();
			float value = Mathf.Abs(current - target) < 0.001f || float.IsNaN(current) || float.IsInfinity(current)
				? target : LowPass(current, target, 0.18f, dt);
			object previous = Te3Net.ClientGaugeWritePort;
			Te3Net.ClientGaugeWritePort = gauge.Target;
			try
			{
				gauge.Set(value);
			}
			finally
			{
				Te3Net.ClientGaugeWritePort = previous;
			}
		}

		// Отчёт по пневматике для секции. Здесь видно, кто в данный момент
		// управляет локомотивом и почему: если 254 не действует, сразу
		// читается — либо блокировка 367 не вставлена, либо перекрыт
		// разобщительный кран.
		private string DescribePneumatics()
		{
			// Поле заполнено PneumaticMaster() выше по этому же FixedUpdate,
			// так что оно отвечает текущему кадру, а не прошлому.
			TE3_395_Behavior master = pneumaticMaster;
			bool iAmMaster = (master == this);
			string who = (master != null ? Te3Sections.Name(master.car) : "никто");
			string cock = "краны254=" + ReadPort(cock254OnePortId) + "/" + ReadPort(cock254TwoPortId)
				+ (Cocks254Open ? "(открыты)" : "(ПЕРЕКРЫТЫ)");
			string why = "";
			if (!iAmMaster)
			{
				why = " ведомая: краны 395 и 254 отрезаны блокировкой 367";
			}
			else if (!Cocks254Open)
			{
				why = " 254 не действует: перекрыт разобщительный кран";
			}
			return "367=" + (CutoutOpen ? "вставлена" : "снята")
				+ " ведёт=" + who
				+ " 395=" + ReadPort(trainBrakePortId)
				+ " 254=" + ReadPort(locoBrakePortId)
				+ " " + cock + why;
		}

		// ------------------------------------------------------------------
		// Состояние секции для соседней
		//
		// На двухсекционном ТЭ-3 пульт в каждой кабине показывает обе
		// секции: «Вода секции 2», «Масло секции 2», плюс лампа насоса.
		// Цифры берём не из своей модели, а у соседнего вагона: у него
		// своя дизель-секция, свои агрегаты и свой тепловой режим.
		// ------------------------------------------------------------------

		// Отдаём наружу только то, что нужно соседу, и только когда мы
		// сами готовы: до разбора портов модель холодная и цифры были бы
		// выдуманными.
		public bool SectionReady
		{
			get { return isInitialized; }
		}

		public float SectionWaterTempC
		{
			get { return Te3Net.IsClient && networkCooling.HasValue ? networkWaterC : thermal.WaterTempC; }
		}

		// Температура масла на выходе из дизеля, перед холодильником.
		public float SectionOilTempC
		{
			get { return Te3Net.IsClient && networkCooling.HasValue ? networkOilC : thermal.OilTempC; }
		}

		public byte SectionCoolingState => Te3Net.IsClient
			? networkCooling ?? ReadManualCooling()
			: (byte)(cooling.State | (thermal.LoadCutout ? Te3CoolingAuto.ThermalCutout : 0));

		public bool SectionThermalLoadCutout => (SectionCoolingState & Te3CoolingAuto.ThermalCutout) != 0;

		internal Newtonsoft.Json.Linq.JObject ThermalSaveData() => thermal.WriteSave();

		public void ApplyNetworkCooling(byte state, float water, float oil)
		{
			if (!Te3Net.IsClient || !(water >= -50f && water <= 120f) || !(oil >= -50f && oil <= 120f))
				return;
			networkCooling = state;
			networkWaterC = water;
			networkOilC = oil;
		}

		// Последняя нагрузка и обороты, с которыми модель обновлялась —
		// для логов автоматики охлаждения (видно, что именно двигало
		// температуру: позиция контроллера или обороты).
		public float SectionLoad01 { get; private set; }

		public float SectionRpm { get; private set; }

		public float SectionOilPressureBar
		{
			get { return thermal.OilPressureShownBar; }
		}

		public bool SectionFuelPumpOn
		{
			get { return isInitialized && IsFuelPumpOn(); }
		}

		// Мощность своей секции: сколько отдаёт её генератор прямо сейчас.
		// Перед разбором портов ноль, чтобы в сумму не попадало мусор.
		public float SectionPowerW
		{
			get { return isInitialized ? lastSectionPowerW : 0f; }
		}

// Сглаженная мощность секции — то, что реально стоит на индикаторе.
			public float SectionShownPowerW
			{
				get { return isInitialized ? shownPowerW : 0f; }
			}

		public bool SectionEngineOn
		{
			get { return isInitialized && ReadEngineOn(); }
		}

		// ------------------------------------------------------------------
		// Данные секции для ламп сброса нагрузки / перегрева / буксования
		// ------------------------------------------------------------------

		// Сила тяги своей секции, Н. Когда своя тяга выключена настройкой,
		// компонент не считает — отдаём ноль, и лампа честно покажет, что
		// секция не тянет.
		public float SectionWheelForceN
		{
			get { return ownTraction != null && ownTraction.IsActive ? ownTraction.SectionWheelForceN : 0f; }
		}

		// Ток генератора своей секции, А. При выключенной своей тяге берём
		// штатный тракт (суммарный ток ТЭД), чтобы лампа видела реальность.
		public float SectionGeneratorCurrentA
		{
			get
			{
				if (ownTraction != null && ownTraction.IsActive)
				{
					return ownTraction.SectionGeneratorCurrentA;
				}
				return tmTotalAmpsPortId != null ? GetVal(tmTotalAmpsPortId) : 0f;
			}
		}

		// Напряжение генератора своей секции, В — признак того, что поле
		// возбудилось. Ноль при вытянутом контроллере означает потерю
		// возбуждения (секция не тянет).
		public float SectionGeneratorVoltageV
		{
			get
			{
				if (ownTraction != null && ownTraction.IsActive)
				{
					return ownTraction.SectionGeneratorVoltageV;
				}
				return genVoltageReadPortId != null ? GetVal(genVoltageReadPortId) : 0f;
			}
		}

		// Скорость локомотива, км/ч — общая для обеих секций.
		public float SectionSpeedKmh
		{
			get { return ReadSpeedKmh(); }
		}

		// Контроллер выведен из нуля по действующей команде тяги.
		public bool SectionThrottleEngaged
		{
			get { return (remoteThrottle ?? GetVal(throttleDrvPortId)) > 0.02f; }
		}

		// Штатный предохранитель перегрева тяговых двигателей этой секции.
		public bool SectionTmOverheatFuseOff
		{
			get { return tmFuseOffPortId != null && GetVal(tmFuseOffPortId) > 0.5f; }
		}

		// Данные для HUD. Собираем одним снимком, чтобы feeder не лез в порты
		// и в нашу модель сам.
		//
		// Тяговый ток и напряжение берём те же, что идут на стрелки приборов в
		// кабине, иначе HUD и кабина показывали бы разное. Ток — суммарный по
		// всем ТЭД (в sim это и есть то, что показывает стрелка), напряжение —
		// генератора. Мощность идёт в ваттах, потому что HUD печатает единицу
		// измерения сам.
		//
		// Мощность, в отличие от тока, СУММИРУЕМ по секциям. Ток в игре один
		// на весь тепловоз, а генератор у каждой секции свой: на настоящем ТЭ-3
		// обе секции тянут один поезд, и киловаттметр машиниста показывает
		// суммарную отдачу локомотива, а не одной секции. Иначе при двух
		// работающих дизелях машинист увидел бы вдвое меньше, чем поезд
		// действительно получает.
		//
		// Уровни песка, топлива и масла штатные, 0..1; HUD ждёт проценты.
		public Te3HudValues CollectHudValues()
		{
			Te3HudValues v = new Te3HudValues();
			v.ready = isInitialized;
			if (!v.ready)
			{
				return v;
			}
			v.speedKmh = ReadSpeedKmh();
			v.engineRpm = ShownDieselRpm();
			v.tractionAmps = lastGaugeAmps;
			v.voltage = lastGaugeVoltage;
			v.powerW = SumTractionPowerW();
			v.oilTempC = SectionOilTempC;
			if (bs != null)
			{
				v.brakePipe = bs.brakePipePressure;
				v.mainReservoir = bs.mainReservoirPressure;
				v.brakeCylinder = bs.brakeCylinderPressure;
			}
			v.sandPct = ReadNormalizedPort(sandPortId) * 100f;
			v.fuelPct = ReadNormalizedPort(fuelPortId) * 100f;
			v.oilPct = ReadNormalizedPort(oilPortId) * 100f;
			return v;
		}

		// Обороты дизеля для тахометра.
		//
		// Штатный de.RPM не связан с нашим контроллером: он остаётся на
		// 400..850 по своему расчёту, а в логе на позиции XVI показывал
		// 805 вместо 850 («RPM=805 (нужно 850)»). Показываем то, что должно
		// быть на этой позиции, а штатное значение оставляем в логе для
		// сверки. На холостом ходу и при выключенном дизеле — наоборот,
		// правды от модели нет, поэтому берём штатные обороты.
		private float ShownDieselRpm()
		{
			TractionOverride own = ownTraction;
			float simRpm = ReadDieselRpm();
			if (own == null || !own.IsActive || !ReadEngineOn())
			{
				return simRpm;
			}
			// Холостая позиция контроллера: дизель должен стоять на холостых,
			// и это единственное значение, где модель совпадает с машиной.
			if (own.SectionNotch <= 0)
			{
				return simRpm;
			}
			float target = traction.DieselRpmForNotch(own.SectionNotch);
			shownRpm = LowPass(shownRpm, target, GaugeTau, Time.fixedDeltaTime);
			return shownRpm;
		}

		// Суммарная тяговая мощность тепловоза по MU-группе.
		//
		// Секции берём через Te3Sections.Group: это ровно те вагоны, которые
		// работают как один тепловоз под одним машинистом. Сцепка без MU, то
		// есть два отдельных тепловоза в сцепе, секциями не считается.
		//
		// В сумму идут только секции с запущенным дизелем: у заглушенной
		// секции POWER_OUT и так ноль, но проверкаengineOn делает расчёт
		// явным и позволяет в логе сразу видеть, кто именно тяжет.
		private float SumTractionPowerW()
		{
			RefreshPowerGroup();
			float sum = 0f;
			for (int i = 0; i < powerBehaviorCache.Count; i++)
			{
				TE3_395_Behavior section = powerBehaviorCache[i];
				if (section == null || !section.SectionEngineOn)
				{
					continue;
				}
				sum += section.ReadHudGeneratorPowerW();
			}
			// Свою секцию берём из того же списка, но если по какой-то причине
			// она туда не попала (например, список ещё строится), не теряем её
			// мощность молча.
			if (powerGroupCache.Count == 0 && SectionEngineOn)
			{
				sum = ReadHudGeneratorPowerW();
			}
			shownPowerW = LowPass(shownPowerW, sum, GaugeTau, Time.deltaTime);
			LogPowerCalculation(sum);
			return shownPowerW;
		}

		private float ReadHudGeneratorPowerW()
		{
			if (FieldSteps.MovementDisabled(car) || FieldSteps.AllMotorsCutOut(car))
				return 0f;

			TractionOverride own = ownTraction;
			float power = own != null && own.IsActive
				? own.SectionGeneratorVoltageV * own.SectionGeneratorCurrentA
				: GetVal(genPowerOutPortId);
			return Mathf.Max(0f, power);
		}

		// Состав MU-группы меняется только на сцепке/расцепке, а сумма
		// мощности считается каждый кадр. Обход кабелей (Group: новый
		// список + Contains) и GetComponent на каждую секцию при этом —
		// лишний мусор и нативные вызовы в каждом кадре. Кэшируем оба
		// списка и обновляем раз в секунду либо при смене состава
		// (другой trainset или другое число вагонов — сцепка/расцепка).
		// Сглаживание LowPass поверх уже гасит переходные процессы, так
		// что секундная свежесть состава на стрелке не видна.
		private List<TrainCar> powerGroupCache;
		private readonly List<TE3_395_Behavior> powerBehaviorCache = new List<TE3_395_Behavior>();
		private float powerGroupCacheTime = -100f;
		private object powerGroupTrainset;
		private int powerGroupCarCount = -1;

		private void RefreshPowerGroup()
		{
			object trainset = car != null ? (object)car.trainset : null;
			int carCount = car != null && car.trainset != null && car.trainset.cars != null
				? car.trainset.cars.Count : -1;
			if (powerGroupCache != null
				&& ReferenceEquals(trainset, powerGroupTrainset)
				&& carCount == powerGroupCarCount
				&& Time.time - powerGroupCacheTime < 1f)
			{
				return;
			}
			powerGroupCache = Te3Sections.Group(car);
			if (Te3LocomotivePairs.TryGetPair(car, out _, out Guid partner))
				powerGroupCache.RemoveAll(section => section != car && Te3LocomotivePairs.SectionId(section) != partner);
			powerGroupCacheTime = Time.time;
			powerGroupTrainset = trainset;
			powerGroupCarCount = carCount;
			powerBehaviorCache.Clear();
			for (int i = 0; i < powerGroupCache.Count; i++)
			{
				TrainCar member = powerGroupCache[i];
				powerBehaviorCache.Add(member != null ? Te3Sections.Behavior(member) : null);
			}
		}

		// Разбор суммы мощности. Раз в секунду: этого хватает, чтобы сравнить
		// поездку одной секцией и поездку двумя, и при этом не превращает лог
		// в простыню. Пишем безусловно, а не через V: ради этого расчёла
		// подробный лог включать не нужно.
		private void LogPowerCalculation(float sum)
		{
			if (Time.time - lastPowerLogTime < 1f)
			{
				return;
			}
			lastPowerLogTime = Time.time;
			List<TrainCar> group = powerGroupCache;
			StringBuilder sb = new StringBuilder();
			sb.Append("секций в MU-группе=").Append(group != null ? group.Count : 0);
			sb.Append(" | ");
			int running = 0;
			for (int i = 0; i < powerBehaviorCache.Count; i++)
			{
				TE3_395_Behavior section = powerBehaviorCache[i];
				if (section == null)
				{
					continue;
				}
				if (section.SectionEngineOn)
				{
					running++;
				}
				sb.Append(Te3Sections.Name(group[i]))
					.Append(section.SectionEngineOn ? "=" : "выкл=")
					.Append((section.ReadHudGeneratorPowerW() / 1000f).ToString("F0"))
					.Append("кВт ");
			}
			sb.Append("| работающих=").Append(running);
			sb.Append(" | СУММА=").Append((sum / 1000f).ToString("F0")).Append("кВт");
			// Лошади для сверки с паспортом: одна секция 2Д100 — это 2000 лс,
			// две секции — 4000 лс. Сумму проще проверять в привычных единицах.
			sb.Append(" (").Append((sum / 735.5f).ToString("F0")).Append("лс)");
			sb.Append(" | своя=").Append((ReadHudGeneratorPowerW() / 1000f).ToString("F0")).Append("кВт");
			sb.Append(" | ").Append(ReadSpeedKmh().ToString("F0")).Append("км/ч");
			// Разбор состава и экземпляров: в MP-логе сумма мощности
			// показывала ровно одну секцию при двух работающих дизелях, и
			// без этих цифр не понять, тот ли это компонент и та ли секция.
			sb.Append(" | экз(я=").Append(GetInstanceID()).Append("):");
			if (powerBehaviorCache != null)
			{
				for (int i = 0; i < powerBehaviorCache.Count; i++)
				{
					TE3_395_Behavior b = powerBehaviorCache[i];
					sb.Append(" ");
					if (b == null)
					{
						sb.Append("<null>");
					}
					else
					{
						sb.Append(b.GetInstanceID()).Append("/")
							.Append((b.ReadHudGeneratorPowerW() / 1000f).ToString("F0"))
							.Append("кВт/")
							.Append(b.SectionEngineOn ? "вкл" : "выкл");
					}
				}
			}
			TE3Log.WriteFile("POWER", sb.ToString());
		}

		private float ReadNormalizedPort(string id)
		{
			if (string.IsNullOrEmpty(id))
			{
				return 0f;
			}
			float value = GetVal(id);
			return value < 0f ? 0f : value;
		}

		// Соседняя секция этого тепловоза или null. Ищем по MU-кабелю:
		// сцепка без MU — это два отдельных тепловоза, а не секции.
		public TE3_395_Behavior PartnerBehavior()
		{
			TrainCar partner = Te3Sections.Partner(car);
			if (partner == null || partner == car)
			{
				return null;
			}
			return partner.GetComponent<TE3_395_Behavior>();
		}

		// Температуры воды и масла, давления масла, топлива и воздух
		// пневмоконтакторов. Значения считает DieselThermalModel по времени
		// работы дизеля и нагрузке, стрелки крутит родной скрипт CCL,
		// читающий эти порты, поэтому здесь только запись в порты.
		//
		// Давление — в барах, температура — в градусах Цельсия: те же единицы,
		// что и у штатных манометров ГР/УР/ТМ/ТЦ выше.
		private void PushThermalGauges(float mainReservoir, float dt, bool manometryOn)
		{
			float dieselRpm = ReadDieselRpm();
			bool engineOn = ReadEngineOn();
			bool fuelPumpOn = IsFuelPumpOn();
			bool automatic = ReadSwitch("AvtomatReg.EXT_IN");
			bool wasCutOut = thermal.LoadCutout;
			cooling.Update(dt, automatic, ReadManualCooling(), engineOn, thermal.WaterTempC, thermal.OilTempC);
			SectionLoad01 = engineOn && !wasCutOut ? ReadThermalLoad() : 0f;
			SectionRpm = dieselRpm;
			thermal.Update(dt, engineOn, SectionLoad01, traction.RpmFraction(dieselRpm),
				mainReservoir, fuelPumpOn, cooling.AirOpening, cooling.FanSpeed, Mathf.Abs(ReadSpeedKmh()));

			if (thermal.LoadCutout)
			{
				// Локальная отсечка: дизель уходит на холостой ход, а
				// положение контроллера и команды второй секции сохраняются.
				SetSimulationInput(throttleDrvPortId, 0f);
				SetSimulationInput("tractionGenerator.EXTERNAL_CURRENT_LIMIT_EXT_IN", 0f);
			}
			if (wasCutOut != thermal.LoadCutout)
				TE3Log.Write("ТЕМП", car.ID + (thermal.LoadCutout ? " сброс нагрузки" : " нагрузка разрешена")
					+ " вода=" + thermal.WaterTempC.ToString("F1") + " масло=" + thermal.OilTempC.ToString("F1"));

			// Приборы обесточены, когда ramp=0, и плавно оживают вместе с ним
			// (см. manometryRamp в PushGauges): стрелки набегают за 1-2 секунды.
			float ms = manometryRamp;
			SetVal(tempWater1PortId, thermal.WaterTempC * ms);
			SetVal(oilTempPortId, thermal.OilTempC * ms);
			// Манометры масла и топлива идут с дребезгом иглы, температуры
			// и воздух — ровно: у них нет зубьев насоса, которые дёргали бы
			// стрелку.
			SetVal(oilPressure1PortId, thermal.OilPressureShownBar * ms);
			SetVal(fuelPressurePortId, thermal.FuelPressureShownBar * ms);
			SetVal(contactorAirPortId, thermal.ContactorAirBarNow * ms);
			PushPartnerSectionGauges(manometryOn);
		}

		// Приборы второй секции в нашей кабине. Показывают соседнюю
		// секцию, а не нашу: на настоящем ТЭ-3 в кабине видно обе секции,
		// и у второй своя вода и своё масло. Приборов ровно два — вода и
		// давление масла, их парные «2». Остальные приборы показывают
		// свою секцию и остаются как есть.
		//
		// В порт fuel_pump2 мод больше ничего не пишет: на префабе это вход
		// тумблера «топливный насос 2», и запись затирала положение ручки
		// каждый кадр, из-за чего пуск второй секции был невозможен.
		//
		// Без сцепки MU порты не трогаем вообще. Если писать в них свои же
		// цифры, машинист увидит на «секции 2» исправный дизель при стоящем
		// втором тепловозе — это хуже, чем пустой прибор, и спутать нельзя.
		private void PushPartnerSectionGauges(bool manometryOn)
		{
			if (tempWater2PortId == null && oilPressure2PortId == null)
			{
				return;
			}
			TE3_395_Behavior partner = PartnerBehavior();
			if (partner == null || !partner.SectionReady)
			{
				// Секция одна либо сосед ещё не поднялся. Обнуляем только
				// когда сосед был и стал не готов, а при одиночном тепловозе
				// не пишем ничего: пусть порт останется в состоянии сима.
				if (partner == null)
				{
					return;
				}
				SetVal(tempWater2PortId, 0f);
				SetVal(oilPressure2PortId, 0f);
				return;
			}
			SetVal(tempWater2PortId, partner.SectionWaterTempC * manometryRamp);
			SetVal(oilPressure2PortId, partner.SectionOilPressureBar * manometryRamp);
		}

		// ------------------------------------------------------------------
		// Цепочка разрешений
		// ------------------------------------------------------------------

		// Общее управление — главный тумблер. Пока он выключен, с кнопок не
		// включается ничего: ни управление машинами, ни питание приборов, ни
		// пуск, ни насос. Уровень 0 (предохранители) не проверяем: он целиком
		// ванильный и всё, что мы читаем, и так находится ниже него.
		private bool IsControlsEnabled()
		{
			return ReadSwitch(obsheePortId);
		}

		// Разрешение по СВОЕЙ кабине, без оглядки на другие секции. Это
		// конечное значение цепочки: его читают и у себя, и по запросу соседней
		// секции, и больше оно никуда не зовёт.
		//
		// Отдельно от IsMachineControlsEnabled() именно потому, что цепочка
		// должна быть ровно в один шаг. Раньше ведомая секция звала
		// IsMachineControlsEnabled() источника, а тот — свою, и при взаимных
		// ссылках А→Б→А→Б… уходила в рекурсию до счётчика глубины. Источники
		// команд фиксируются при пуске, поэтому встречная фиксация вполне
		// возможна: запустили А из кабины Б, потом Б из кабины А — и обе
		// секции со ссылками друг на друга гасили бы работающие дизели.
		private bool LocalMachineControlsEnabled()
		{
			return IsControlsEnabled() && ReadSwitch(mashinamiPortId);
		}

		// Управление машинами разрешает только пуск дизеля и топливный насос,
		// но само разрешение выдаётся общим управлением.
		//
		// На секции Б цепочка собирается из ведущей кабины: общее управление и
		// управление машинами берём с секции А, а на самой Б проверяем только
		// ванильный предохранитель пускателя. Ручки Б при этом мертвы, и
		// машинист в её кабине ничего не переключает, кроме fuse.
		private bool IsMachineControlsEnabled()
		{
			TE3_395_Behavior src = CommandSource();
			if (src == null || src == this)
			{
				return LocalMachineControlsEnabled();
			}
			// Ровно один шаг, без рекурсии: спрашиваем у источника только его
			// собственную кабину. Дальше не идём никуда.
			return src.LocalMachineControlsEnabled() && starterFuseKnown && starterFuseOn;
		}

		// Приборы — единственный потребитель, который не проходит через общее
		// управление и управление машинами: это отдельная цепь, и на стоянке
		// приборы должны работать при выключенном двигателе. Иначе нельзя
		// посмотреть давление перед пуском или при смене кабины.
		private bool IsManometryOn()
		{
			return ReadSwitch(manometryOnPortId);
		}

		// Топливный насос разрешён только при общем управлении и управлении
		// машинами.
		//
		// На секции Б насос включается тумблером «топливный насос 2» в кабине,
		// из которой её запускали. Пока дизель работает, читаем именно оттуда:
		// если машинист перешёл в соседнюю кабину, секция Б обязана продолжать
		// тянуть насос от прежней, а не от пустой.
		private bool IsFuelPumpOn()
		{
			if (!IsMachineControlsEnabled())
			{
				return false;
			}
			TE3_395_Behavior src = CommandSource();
			if (src != null && src != this)
			{
				return src.ReadSwitch(src.fuelPump2PortId);
			}
			return ReadSwitch(fuelPump1PortId);
		}

		// Команда пуска дизеля секции Б: кнопка «пуск 2 секции» в кабине, из
		// которой её запускают. На ведущей секции это собственный тумблер пуска.
		private bool IsIgnitionRequested()
		{
			TE3_395_Behavior src = CommandSource();
			if (src != null && src != this)
			{
				return src.ReadSwitch(src.start2SectionPortId);
			}
			return ReadSwitch(ignitionPortId);
		}

		// Система залита: рабочее давление топлива достигнуто.
		private bool IsFuelPressureReady()
		{
			return thermal.FuelPressureReady;
		}

		// Пуск разрешён только при живом разрешении на управление машинами,
		// включённом насосе и залитой системе. Дизель без топлива не
		// заводится, поэтому запрещаем пуск заранее, а не ждём отказа.
		private bool CanStartEngine()
		{
			return IsMachineControlsEnabled() && IsFuelPumpOn() && IsFuelPressureReady();
		}

		// Дизель должен работать только пока есть и разрешение, и топливо.
		// Если пропало хоть одно из двух — перекрываем подачу через штатный
		// FuelCutoff, и дизель глохнет как заглох бы на тепловозе.
		//
		// Автоматическая отсечка действует на вход дизеля на время расчёта.
		private void ApplyFuelCutoff()
		{
			bool engineOn = ReadEngineOn();
			UpdateColdStall(engineOn);
			fuelCutoffApplied = coldStallActive || (engineOn && !CanStartEngine());
			if (fuelCutoffApplied)
			{
				SetSimulationInput(emergencyEngineOffPortId, 1f);
			}
		}

		// Холодный дизель под резко взятой нагрузкой глохнет. Пока вода ниже
		// ColdStallTempC, следим за скоростью набора нагрузки (доли мощности
		// 0..1): набежало ColdStallLoadRise за окно ColdStallWindow — глушим.
		// Счётчик «прилипающий»: медленное движение к нему не копится, а резкий
		// бросок контроллера проходит порог сразу. Прогретый дизель не глушим.
		private void UpdateColdStall(bool engineOn)
		{
			float load = thermal.LoadCutout ? 0f : remoteThrottle ?? GetVal(throttleDrvPortId);
			if (coldStallActive)
			{
				bool ignition = IsIgnitionRequested();
				if (!ignition)
					coldStallStarterReleased = true;
				else if (coldStallStarterReleased && !engineOn && load <= 0.01f && CanStartEngine())
				{
					coldStallActive = false;
					coldStallRise = 0f;
					coldStallLastLoad = load;
				}
				return;
			}
			if (!engineOn)
			{
				coldStallRise = 0f;
				coldStallLastLoad = load;
				return;
			}
			float rise = load - coldStallLastLoad;
			coldStallLastLoad = load;
			if (rise > 0f)
			{
				coldStallRise += rise;
			}
			coldStallRise -= coldStallRise * Mathf.Clamp01(Time.fixedDeltaTime / ColdStallWindow);
			if (thermal.WaterTempC >= ColdStallTempC)
			{
				// Дизель прогрелся — блокировка снимается.
				coldStallActive = false;
				coldStallRise = 0f;
				return;
			}
			if (!coldStallActive && coldStallRise >= ColdStallLoadRise)
			{
				coldStallActive = true;
				coldStallStarterReleased = false;
				TE3Log.Write("START", "[" + Te3Sections.Name(car) + "]"
					+ " холодный дизель " + thermal.WaterTempC.ToString("F1")
					+ "°C: резкий набор позиций → глушим");
			}
		}

		// На ведомой секции команда «пуск 2 секции» идёт в штатный порт.
		// Его обновления запускают EngStart в префабе и передаются Multiplayer.
		private void GateMachineControls()
		{
			RefreshStarterFuse(false);
			TE3_395_Behavior src = CommandSource();
			if (src == null || src == this)
			{
				ReleaseRelayedStarter();
				if (!IsMachineControlsEnabled())
					SetSimulationInput(fuelPump1PortId, 0f);
				if (!CanStartEngine())
				{
					SetSimulationInput(ignitionPortId, 0f);
				}
				return;
			}
			// Секция Б: own-тумблеры гасим, «насос 2» тоже — на этой секции
			// он управлял бы третьей, которой нет.
			SetSimulationInput(fuelPump1PortId, 0f);
			SetSimulationInput(fuelPump2PortId, 0f);
			relayedStarter = CanStartEngine() && src.ReadSwitch(src.start2SectionPortId);
			SetVal(ignitionPortId, relayedStarter ? 1f : 0f);
		}

		private void ReleaseRelayedStarter()
		{
			if (!relayedStarter)
				return;
			relayedStarter = false;
			SetVal(ignitionPortId, 0f);
		}

		private bool ReadSwitch(string portId)
		{
			return portId != null && GetVal(portId) > 0.5f;
		}

		private string DescribeThermalPorts()
		{
			return "вода1=" + ReadPort(tempWater1PortId)
				+ " масло=" + ReadPort(oilTempPortId)
				+ " P_масла1=" + ReadPort(oilPressure1PortId)
				+ " P_топл=" + ReadPort(fuelPressurePortId)
				+ " P_конт=" + ReadPort(contactorAirPortId)
				+ " | цепь: общее=" + ReadPort(obsheePortId)
				+ " машинами=" + ReadPort(mashinamiPortId)
				+ " приборы=" + ReadPort(manometryOnPortId)
				+ " насос=" + ReadPort(fuelPump1PortId)
				+ " пуск=" + ReadPort(ignitionPortId)
				+ " клапан=" + ReadPort(emergencyEngineOffPortId)
				+ " дизель=" + (ReadEngineOn() ? "ВКЛ" : "выкл")
				+ " залито=" + (IsFuelPressureReady() ? "да" : "нет")
				+ " | роль=" + (isLeadingSection ? "А" : "Б")
				+ " команды_из=" + DescribeCommandSource()
				+ " насос_задан=" + (IsFuelPumpOn() ? "да" : "нет")
				+ " пуск_задан=" + (IsIgnitionRequested() ? "да" : "нет")
				+ " fuse=" + (starterFuseKnown ? (starterFuseOn ? "вкл" : "выкл") : "нет");
		}

		// Откуда идут команды на эту секцию прямо сейчас. Пока дизель
		// работает, это кабина, из которой его запустили, и она не меняется от
		// перехода машиниста в соседнюю.
		private string DescribeCommandSource()
		{
			if (commandSource == null || commandSource == this)
			{
				return "своя";
			}
			return "кабина " + Te3Sections.Name(commandSource.car)
				+ (ReadEngineOn() ? " (зафиксирована при пуске)" : "");
		}

		// ------------------------------------------------------------------
		// Тяговые характеристики и тяговая электрика
		// ------------------------------------------------------------------

		// Паспортный ограничитель скорости. Компонент живёт на секции
		// (вешается в TrainCar_Start_Patch), сам себя в LiveSections не
		// регистрирует — регистрация и расчёт в UpdateSpeedLimiter().
		private Te3SpeedLimiter speedLimiter;
		private bool speedLimiterSearched;

		private void ApplySpeedLimiter()
		{
			if (!speedLimiterSearched)
			{
				speedLimiterSearched = true;
				speedLimiter = GetComponent<Te3SpeedLimiter>();
				if (speedLimiter == null)
				{
					TE3Log.Write("ЛИМИТЕР", "компонент Te3SpeedLimiter на секции не найден");
					return;
				}
			}
			if (speedLimiter == null)
			{
				return;
			}
			speedLimiter.UpdateSpeedLimiter();
		}

		private void UpdateTraction()
		{
			CalibrateFromSim();
			// Тягой владеет TractionOverride: он считает момент на
			// колёсах по паспорту и перекрывает штатную цепь. Здесь мы
			// только берём его результат для приборов и для лога —
			// иначе стрелки показывали бы силу, которой на колёсах
			// уже нет.
			TractionOverride own = ownTraction;
			float speedKmh = ReadSpeedKmh();
			float dieselRpm = ReadDieselRpm();
			bool engineOn = ReadEngineOn();

			// Время с запуска дизеля ведём ДО ветвления по своей тяге: ток
			// заряда батареи и напряжение цепей управления живут на секции и
			// с выключенной своей тягой. Раньше отсчёт шёл только в ветке
			// включённой тяги, и на ведомой секции батарея застывала на
			// стартовом токе, а цепи — на максимуме, без плавного подъёма.
			if (engineOn && engineOnTime < 0f)
			{
				engineOnTime = 0f;
			}
			else if (!engineOn)
			{
				engineOnTime = -1f;
			}
			else
			{
				engineOnTime += Time.fixedDeltaTime;
			}
			float batteryCurrentNow = (engineOn && engineOnTime >= 0f)
				? traction.BatteryChargeCurrent(engineOnTime) : 0f;
			// Цепи управления питаются от аккумулятора/генератора и оживают
			// сразу после включения общего управления — не по пуску дизеля.
			// До этого стрелка стоит на нуле, а после — плавно набегает.
			float ctrlTarget = IsControlsEnabled()
				? traction.ControlVoltage(batteryCurrentNow) : 0f;
			ctrlVoltageSmooth = LowPass(ctrlVoltageSmooth, ctrlTarget,
				CtrlVoltageTau, Time.fixedDeltaTime);

			// Компонент остаётся на секции даже при выключенной своей тяге
			// (выключатель в настройках), и тогда все его значения — нули.
			// Поэтому проверяем не только наличие компонента, но и то, что
			// он действительно считает.
			if (own == null || !own.IsActive)
			{
				// Своя тяга выключена. Приборы показываем те же, что и
				// при включённой: напряжение и ток идут через LowPass к
				// штатным портам игры, а не прыгают на сыром значении.
				// В M62Logic так же — displayAmps/displayVolts всегда
				// ведутся к своей целевой величине через MoveTowards.
				float simVoltage = genVoltageReadPortId != null ? GetVal(genVoltageReadPortId) : 0f;
				float simAmps = tmTotalAmpsPortId != null ? GetVal(tmTotalAmpsPortId) : 0f;
				float dtOff = Time.fixedDeltaTime;
				if (!shownValid)
				{
					shownValid = true;
					shownVoltage = simVoltage;
					shownAmps = simAmps;
					shownPowerW = 0f;
					shownRpm = 0f;
				}
				shownVoltage = LowPass(shownVoltage, simVoltage, GaugeTau, dtOff);
				shownAmps = LowPass(shownAmps, simAmps, GaugeTau, dtOff);
				lastGaugeVoltage = shownVoltage;
				lastGaugeAmps = shownAmps;
				// Даже при выключенной своей тяге батарея и цепи управления
				// живут: пока дизель работает, ток заряда и напряжение цепей
				// есть. Раньше здесь жёстко писался ноль, и на секции с
				// выключенной своей тягой эти две стрелки гасли.
				float offBatA = batteryCurrentNow;
				SetVal(genVoltagePortId, lastGaugeVoltage);
				SetVal(genCurrentPortId, lastGaugeAmps);
				SetVal(batCurrentPortId, offBatA);
				SetVal(ctrlVoltagePortId, ctrlVoltageSmooth);
				LogElectricGauges(engineOn, false, offBatA, ctrlVoltageSmooth);
			lastSectionPowerW = genPowerOutPortId != null ? GetVal(genPowerOutPortId) : 0f;
			if (lastSectionPowerW < 0f)
			{
				lastSectionPowerW = 0f;
			}
				// Своя тяга выключена, но поезд всё равно должен ехать на
				// штатной цепи. Раньше в этой ветке диагностики не было вовсе,
				// и при неработающей тяге в логе не оставалось ни одного
				// следа: видно только «0кВт». Теперь пишем весь штатный тракт
				// — дроссель, цель регулятора, ток, напряжение, поле, момент,
				// обороты ТЭД, редуктор и slugs — чтобы было видно, на каком
				// звене тяга обрывается и куда крутить в CCL.
				if (TE3Log.Verbose && Time.time - lastTractionLogTime >= 0.5f)
				{
					lastTractionLogTime = Time.time;
					TE3Log.V("SIM", string.Join(" ",
						"[" + Te3Sections.Name(car) + "]",
						"v=" + speedKmh.ToString("F1"),
						"| " + DescribeNativeChain()));
				}
				return;
			}

			fieldMode = own.SectionFieldMode;
			float totalForce = own.SectionWheelForceN;
			float motorCurrent = own.SectionGeneratorCurrentA;
			float batteryCurrent = batteryCurrentNow;
			float generatorVoltage = own.SectionGeneratorVoltageV;
			float controlVoltage = ctrlVoltageSmooth;

			// Приборы показывают нашу модель, а не штатную цепь: её
			// момент перекрыт, и напряжение с током описывают уже не ту
			// силу, которая едет в игре.
			//
			// Всё это прогоняем через LowPass: ступень поля включается
			// мгновенно и меняет ток с 1511 А на 2458 А, из-за чего стрелки
			// подпрыгивали. Физика при этом не сглаживается — фильтр стоит
			// только на выходе к индикаторам.
			float dt = Time.fixedDeltaTime;
			if (!shownValid)
			{
				shownValid = true;
				shownVoltage = generatorVoltage;
				shownAmps = motorCurrent;
				shownPowerW = 0f;
				shownRpm = 0f;
			}
			shownVoltage = LowPass(shownVoltage, generatorVoltage, GaugeTau, dt);
			shownAmps = LowPass(shownAmps, motorCurrent, GaugeTau, dt);
			shownPowerW = LowPass(shownPowerW, own.SectionPowerW, GaugeTau, dt);
			lastGaugeVoltage = shownVoltage;
			lastGaugeAmps = shownAmps;

			SetVal(genVoltagePortId, lastGaugeVoltage);
			SetVal(genCurrentPortId, lastGaugeAmps);
			SetVal(batCurrentPortId, batteryCurrent);
			SetVal(ctrlVoltagePortId, controlVoltage);
			LogElectricGauges(engineOn, true, batteryCurrent, controlVoltage);

			// Мощность этой секции — своя, по нашему моменту и скорости.
			lastSectionPowerW = own.SectionPowerW;

			float actualAccel = MeasureAcceleration(speedKmh, Time.time);

			if (TE3Log.Verbose && Time.time - lastTractionLogTime >= 0.25f)
			{
				lastTractionLogTime = Time.time;
				// Массу считаем один раз: раньше TrainMassKg (обход состава
				// + HashSet) вызывался трижды на строку — здесь дважды и
				// ещё раз внутри GradePermille.
				float trainMassKg = TrainMassKg();
				float simForceN = SimTractiveForceN();
				// Одна строка на замер: модель и штатный sim в одной строке.
				// Имя секции обязательно: их две, строки чередуются, и без
				// метки нельзя понять, чья это скорость и чей ток.
				TE3Log.V("CAL", string.Join(" ",
					"[" + Te3Sections.Name(car) + "]",
					"v=" + speedKmh.ToString("F1"),
					"поз=" + own.SectionNotch,
					"д=RPM" + dieselRpm.ToString("F0")
						+ "->" + traction.DieselRpmForNotch(own.SectionNotch).ToString("F0"),
					"тяга=" + (traction.DemandForNotch(own.SectionNotch) * 100f).ToString("F0") + "%",
					"поле=" + fieldMode,
					"| модель: F=" + (totalForce / 1000f).ToString("F1") + "кН"
						+ " P=" + (totalForce * speedKmh / 3.6f / 1000f).ToString("F0") + "кВт"
						+ " U=" + generatorVoltage.ToString("F0") + "В"
						+ " I=" + motorCurrent.ToString("F0") + "А"
						+ " a_мод=" + traction.Acceleration(totalForce, speedKmh).ToString("F3"),
					"| приборы: U=" + lastGaugeVoltage.ToString("F0") + "В"
						+ " I=" + lastGaugeAmps.ToString("F0") + "А"
						+ " (своя тяга)",
					"| факт: a=" + actualAccel.ToString("F3")
						+ " R=" + ((simForceN - trainMassKg * actualAccel) / 1000f).ToString("F1") + "кН"
						+ " m=" + (trainMassKg / 1000f).ToString("F0") + "т"
						+ " i=" + GradePermille(actualAccel, speedKmh, trainMassKg, simForceN).ToString("F1") + "‰",
					"| sim: " + DescribeNativeChain()));
			}
		}

		// Масса всего поезда в кг. На горке по ней считается сопротивление
		// и уклон, а модель знает только массу тепловоза (120 т), поэтому
		// вагоны надо учесть отдельно.
		private float TrainMassKg()
		{
			if (car == null)
			{
				return 120000f;
			}
			float total = 0f;
			// trainset.cars у мультисекционного тепловоза содержит и
			// повторы одного и того же вагона, поэтому по ссылке отсекаем
			// дубликаты. Без этого двухсекционный ТЭ-3 показывал 264 т
			// вместо настоящих ~132 т: секция была посчитана дважды.
			HashSet<TrainCar> seen = new HashSet<TrainCar>();
			if (car.trainset != null && car.trainset.cars != null)
			{
				for (int i = 0; i < car.trainset.cars.Count; i++)
				{
					TrainCar other = car.trainset.cars[i];
					if (other == null || other.massController == null || !seen.Add(other))
					{
						continue;
					}
					total += other.massController.TotalMass;
				}
			}
			if (!seen.Contains(car) && car.massController != null)
			{
				total += car.massController.TotalMass;
			}
			if (!massLogged)
			{
				massLogged = true;
				TE3Log.Write("МАССА", "поезд: вагонов в trainset=" +
					(car.trainset != null && car.trainset.cars != null ? car.trainset.cars.Count : 0)
					+ " учтено уникальных=" + seen.Count
					+ " масса=" + (total / 1000f).ToString("F1") + " т"
					+ " (rb=" + (car.rb != null ? car.rb.mass : 0f) + " кг)");
			}
			return total > 1000f ? total : 120000f;
		}

		private bool massLogged;

		// Настоящая сила тяги в игре: момент на колёсах делим на радиус.
		// Это то, что реально прикладывает штатный DrivingForce.
		private float SimTractiveForceN()
		{
			return transmissionTorquePortId != null
				? GetVal(transmissionTorquePortId) / Mathf.Max(traction.WheelRadiusM, 0.01f)
				: 0f;
		}

		// Уклон в промилле по штатному моменту sim. Считать его от модельной
		// силы нельзя: модель завышена в разы, и на пологом разгоне
		// малая ошибка силы превращалась в ошибку уклона в 10 раз
		// (в замере от 14:49 вышло -3‰ вместо +1,8‰ на настоящей горке).
		// Момент со штатных колёс берём из transmission.TORQUE_OUT,
		// делим на радиус колеса и получаем настоящую силу тяги.
		// Радиус — паспортный из модели (0,525 м, в бандле тоже 0,525):
		// раньше здесь стояла константа 0,58 — fossil от эпохи редуктора
		// 4,13, занижавшая силу на ~10%.

		private float GradePermille(float accel, float kmh)
		{
			return GradePermille(accel, kmh, TrainMassKg(), SimTractiveForceN());
		}

		private float GradePermille(float accel, float kmh, float mass, float simForce)
		{
			if (mass <= 0f)
			{
				return 0f;
			}
			if (simForce <= 1f)
			{
				return 0f;
			}
			// Остаток силы, не объяснённый ускорением: сопротивление
			// плюс уклон.
			float residual = simForce - mass * accel;
			float specific = 1.5f + 0.045f * kmh;
			float slopeForce = residual - specific / 1000f * mass * 9.81f;
			return slopeForce / (mass * 9.81f) * 1000f;
		}

		// Фактическое ускорение из скорости: на горке без него нельзя
		// отличить сопротивление от тяги, потому что модель считает
		// только тягу и ничего не знает про уклон.
		private float lastSpeedSample;
		private float lastSpeedSampleTime;
		private float measuredAccel;
		// Чаще замеряем: при пороге в секунду начало разгона проезжалось
		// между двумя строками, и переход ПП→ОП1 не попадал в данные.
		private const float SpeedSampleWindowS = 0.25f;

		private float MeasureAcceleration(float speedKmh, float now)
		{
			if (lastSpeedSampleTime <= 0f)
			{
				lastSpeedSample = speedKmh;
				lastSpeedSampleTime = now;
				measuredAccel = 0f;
				return measuredAccel;
			}
			float dt = now - lastSpeedSampleTime;
			if (dt < SpeedSampleWindowS)
			{
				return measuredAccel;
			}
			float dv = (speedKmh - lastSpeedSample) / 3.6f;
			// Усреднение по окну: одиночный замер на ступени поля
			// давал бы всплеск ±0.3 м/с².
			measuredAccel = measuredAccel * 0.45f + (dv / dt) * 0.55f;
			lastSpeedSample = speedKmh;
			lastSpeedSampleTime = now;
			return measuredAccel;
		}

// Что локомотив реально показывает в своей штатной цепи. Ничего в неё
		// не пишем: по логу от 14:10 цепь полностью живая (U_gen_sim до 600 В,
		// поле работает, ступени переключаются), а запись поверх неё либо
		// удваивает тягу, либо душит её до нуля.
		private string DescribeNativeChain()
		{
			// Полный тракт тяги штатного sim. Каждый блок — отдельный
			// компонент CCL, по которому крутим вручную: дизель, цель
			// регулятора мощности, генератор, ТЭД, редуктор, колёса и
			// slugs (внешняя цепь, от которой зависит суммарный ток).
			//
			// Названия портов — из бандла ТЭ-3: de.RPM, de.THROTTLE,
			// de.LOAD_TORQUE, de.RPM_NORMALIZED, de.MAX_POWER,
			// de.ENGINE_ON | tractionGenerator.GOAL_POWER,
			// GOAL_RPM_NORMALIZED, THROTTLE, EXCITATION, POWER_IN,
			// POWER_OUT, LOAD_TORQUE, DYNAMIC_BRAKE, VOLTAGE |
			// tm.AMPS_PER_TM, TOTAL_AMPS, MOTOR_VOLTS, EFFECTIVE_RESISTANCE,
			// SINGLE_MOTOR_EFFECTIVE_RESISTANCE, FIELD_FLUX, TORQUE_OUT,
			// RPM_NORMALIZED, ACTIVE_CONFIGURATION, PENDING_CONFIGURATION,
			// WORKING_TRACTION_MOTORS, CURRENT_LIMIT_REQUEST,
			// CONTACTOR_CHANGE, POWER_IN, POWER_OUT, DYNAMIC_BRAKE_ACTIVE,
			// TMS_STATE, and tmRpmCalculator.TM_RPM | transmission.TORQUE_IN,
			// TORQUE_OUT, GEAR_RATIO | traction.TORQUE_IN,
			// WHEEL_RPM_EXT_IN, WHEEL_SPEED_KMH_EXT_IN |
			// slugsPowerCalculator.EXTERNAL_AMPS_EXT_IN,
			// EXTERNAL_EFFECTIVE_RESISTANCE_EXT_IN.
			string F0(string id) { return id != null ? GetVal(id).ToString("F0") : "?"; }
			string F1(string id) { return id != null ? GetVal(id).ToString("F1") : "?"; }
			string F2(string id) { return id != null ? GetVal(id).ToString("F2") : "?"; }
			string F3(string id) { return id != null ? GetVal(id).ToString("F3") : "?"; }
			string F4(string id) { return id != null ? GetVal(id).ToString("F4") : "?"; }
			string kW(string id) { return id != null ? (GetVal(id) / 1000f).ToString("F0") : "?"; }
			string kNm(string id) { return id != null ? (GetVal(id) / 1000f).ToString("F0") : "?"; }

			string deRpm = F0(engineRpmPortId);
			string deThr = F2(deThrottlePortId);
			string deLoad = kNm(deLoadTorquePortId);
			string deRpmN = F2(deRpmNormPortId);
			string deP = kW(deMaxPowerPortId);
			string deOn = engineOnPortId != null ? GetVal(engineOnPortId).ToString("F0") : "?";

			string notch = throttleNotchPortId != null ? GetVal(throttleNotchPortId).ToString("F0") : "?";
			string goalKw = kW(genGoalPowerPortId);
			string goalRpm = F2(genGoalRpmNormPortId);

			string genThr = F2(genThrottlePortId);
			string genV = F0(genVoltageReadPortId);
			string genExc = F2(genExcitationPortId);
			string genPin = kW(genPowerInPortId);
			string genPout = kW(genPowerOutPortId);
			string genLoad = kNm(genLoadTorquePortId);
			string genDb = F0(genDynBrakePortId);

			string tmU = F0(tmVoltsPortId);
			string tmi = F0(tmAmpsPerTmPortId);
			string tmiSum = F0(tmTotalAmpsPortId);
			string tmReff = F4(tmEffectiveResPortId);
			string tmR1 = F4(tmResistancePortId);
			string tmFlux = F2(tmFieldFluxPortId);
			string tmM = kNm(tmTorqueOutPortId);
			string tmRpm = F0(tmRpmPortId);
			string tmRpmN = F2(tmRpmNormalizedPortId);
			string tmAct = F0(tmActiveConfigPortId);
			string tmPend = F0(tmPendingConfigPortId);
			string tmWork = F0(tmWorkingMotorsPortId);
			string tmLim = F0(tmCurrentLimitPortId);
			string tmCont = F0(tmContactorPortId);
			string tmPr = kW(tmPowerInPortId);
			string tmPout = kW(tmPowerOutPortId);
			string tmDb = F0(tmDynBrakePortId);
			string tmTms = F0(tmTmsStatePortId);

			string trMIn = kNm(transmissionTorqueInPortId);
			string trMOut = kNm(transmissionTorquePortId);
			string trGear = F3(transmissionGearPortId);

			string trIn = kNm(tractionTorquePortId);
			string whRpm = F0(tractionWheelRpmPortId);
			string whKmh = F1(wheelSpeedPortId);

			string sgI = F0(slugsTotalAmpsPortId);
			string sgR = F4(slugsEffResPortId);
			string sgEI = F0(slugsExtAmpsPortId);
			string sgER = F4(slugsExtResPortId);

			// Пусковая цепь включения и защиты тяги. Тяга «сломалась» без
			// единой ошибки, если в кабине не включены «общее/машинами»,
			// сработал предохранитель генератора или разрядился автомат
			// токовой защиты — раньше этого в логе не было видно.
			string on0 = obsheePortId != null ? GetVal(obsheePortId).ToString("F0") : "?";
			string on1 = mashinamiPortId != null ? GetVal(mashinamiPortId).ToString("F0") : "?";
			string on2 = manometryOnPortId != null ? GetVal(manometryOnPortId).ToString("F0") : "?";
			string on3 = fuelPump1PortId != null ? GetVal(fuelPump1PortId).ToString("F0") : "?";
			string on4 = ignitionPortId != null ? GetVal(ignitionPortId).ToString("F0") : "?";
			string on5 = emergencyEngineOffPortId != null ? GetVal(emergencyEngineOffPortId).ToString("F0") : "?";
			string rev = F2(reverserPortId);
			string genFuse = F0(genFuseOffPortId);
			string genLim = F0(genExtLimitPortId);
			string tmFuse = F0(tmFuseOffPortId);
			int combPos = CombineCockPosition();
			string comb = combPos == 0 ? "экстр" : (combPos == 2 ? "двойн" : "поездн");

			return "диз: RPM=" + deRpm + " дрос=" + deThr + " Mнаг=" + deLoad
				+ "н·м N=" + deRpmN + " P=" + deP + "кВт вкл=" + deOn
				+ " | throttle: поз=" + notch + " Pgoal=" + goalKw + "кВт Rgoal=" + goalRpm
				+ " | ген: дрос=" + genThr + " U=" + genV + "В возб=" + genExc
				+ " Pвх=" + genPin + "кВт Pвых=" + genPout + "кВт Mнаг=" + genLoad + "н·м dyn=" + genDb
				+ " | ТЭД: U=" + tmU + "В I_ТМ=" + tmi + "А I_сум=" + tmiSum
				+ "А Rэфф=" + tmReff + " R_1=" + tmR1 + " flux=" + tmFlux
				+ " M=" + tmM + "н·м об=" + tmRpm + " N=" + tmRpmN
				+ " конфиг=" + tmAct + " ож=" + tmPend + " раб=" + tmWork
				+ " огр=" + tmLim + " конт=" + tmCont + " Pвх=" + tmPr
				+ "кВт Pвых=" + tmPout + "кВт dyn=" + tmDb + " TMS=" + tmTms
				+ " | ред: Mвх=" + trMIn + "н·м Mвых=" + trMOut + "н·м кр=" + trGear
				+ " | тяга: Mвх=" + trIn + "н·м wRPM=" + whRpm + " v=" + whKmh + "км/ч"
				+ " | slugs: I=" + sgI + "А Rэфф=" + sgR + " extI=" + sgEI + "А extR=" + sgER
				+ " | вкл: об=" + on0 + " маш=" + on1 + " приб=" + on2 + " насос=" + on3
				+ " пуск=" + on4 + " клап=" + on5 + " рев=" + rev + " комб=" + comb
				+ " | защ: генФ=" + genFuse + " предТМ=" + tmFuse + " токОгр=" + genLim;
		}

		// Скорость тепловоза — модуль скорости кузова, как в M62Logic
		// (M62Controller.SpeedKmh: rb.velocity.magnitude * 3.6f).
		//
		// Раньше здесь читался порт traction.WHEEL_SPEED_KMH_EXT_IN, и HUD
		// расходился с игровым спидометром на 30 км/ч. Причина в том, что
		// игровой спидометр берёт продольную проекцию
		// (TrainCar.GetForwardSpeed — InverseTransformDirection(rb.velocity).z),
		// а порт отдаёт величину, которую штатный TractionPortsFeeder сам
		// домешивает пробуксовкой и сглаживанием. Числа разные по построению,
		// поэтому сравнивать их нельзя: HUD должен показывать то же, что
		// стрелка в кабине.
		private float ReadSpeedKmh()
		{
			if (car == null || car.rb == null)
			{
				return 0f;
			}
			return car.rb.velocity.magnitude * 3.6f;
		}

		private float ReadDieselRpm()
		{
			if (engineRpmPortId == null)
			{
				return 0f;
			}
			float value = GetVal(engineRpmPortId);
			return value < 0f ? 0f : value;
		}

		// Диагностика стрелок тока заряда батареи и напряжения цепей
		// управления: печатает, что реально уходит на порты, — чтобы поймать
		// причину молчания (своя тяга выключена, порт не найден, ноль).
		private void LogElectricGauges(bool engineOn, bool ownActive,
			float batA, float ctrlV)
		{
			if (!TE3Log.Verbose || Time.time - lastElecLogTime < 3f)
			{
				return;
			}
			lastElecLogTime = Time.time;
			TE3Log.V("ЭЛ", "[" + Te3Sections.Name(car) + "]"
				+ " своя=" + (ownActive ? 1 : 0)
				+ " двиг=" + (engineOn ? 1 : 0)
				+ " U_ген=" + PortF0(genVoltagePortId)
				+ " I_ген=" + PortF0(genCurrentPortId)
				+ " I_бат=" + PortF0(batCurrentPortId)
				+ " U_упр=" + PortF0(ctrlVoltagePortId)
				+ " (пишем бат=" + batA.ToString("F1")
				+ " упр=" + ctrlV.ToString("F1") + ")");
		}

		private string PortF0(string id)
		{
			return id != null ? GetVal(id).ToString("F0") : "?";
		}

		private byte ReadManualCooling()
		{
			return (byte)((ReadSwitch(zhVerhPortId) ? Te3CoolingAuto.Upper : 0)
				| (ReadSwitch(zhLeftPortId) ? Te3CoolingAuto.Left : 0)
				| (ReadSwitch(zhRightPortId) ? Te3CoolingAuto.Right : 0)
				| (ReadSwitch(muftaPortId) ? Te3CoolingAuto.Fan : 0));
		}

		private float ReadThermalLoad()
		{
			float power = ownTraction != null && ownTraction.IsActive
				? ownTraction.SectionGeneratorVoltageV * ownTraction.SectionGeneratorCurrentA
				: GetVal(genPowerOutPortId);
			return Mathf.Clamp01(power / (traction.GeneratorRatedVoltageV * traction.GeneratorContinuousCurrentA));
		}

		private bool ReadEngineOn()
		{
			if (engineOnPortId != null)
			{
				return GetVal(engineOnPortId) > 0.5f;
			}
			return traction.RpmFraction(ReadDieselRpm()) > 0.01f;
		}

		// -------- Публичные аксессоры для диагностики (Te3TractionDiagnostics) --------

		public bool DiagIsLeadingSection()
		{
			return isLeadingSection;
		}

		public bool DiagReadEngineOn()
		{
			return ReadEngineOn();
		}

		public bool DiagGetColdStallActive()
		{
			return coldStallActive;
		}

		public bool DiagGetFuelCutoffApplied()
		{
			return fuelCutoffApplied;
		}

		public TractionOverride DiagGetOwnTraction()
		{
			return ownTraction;
		}

		public string DiagDescribeCommandSource()
		{
			return DescribeCommandSource();
		}

		public string DiagGetContactorStates()
		{
			var tc = car.GetComponent<Te3TractionContactors>();
			if (tc == null)
			{
				return "нет";
			}
			return tc.DiagGetContactorStates();
		}

		// Реальные параметры машины из портов игры вместо datasheet:
		// редуктор, максимум оборотов, холостые, ток на ТЭД.
		private void CalibrateFromSim()
		{
			if (simCalibrated)
			{
				return;
			}
			simCalibrated = true;
			traction.ConfigureFromSim(
				GetVal("transmission.GEAR_RATIO"),
				GetVal("de.MAX_RPM"),
				GetVal("de.IDLE_RPM_NORMALIZED"),
				GetVal("tm.MAX_AMPS_PER_TM"),
				0f,
				0f,
				0f);
			TE3Log.WriteFile("POWER", traction.Describe());
		}

		private void SetVal(string id, float value)
		{
			// Клиент не пишет в порты: симуляцию и приборы ведёт хост,
			// значения приходят по сети. Иначе локальный просчёт дерётся
			// с сетевым — стрелки двоятся и дрожат.
			if (!Te3Net.IsAuthority)
			{
				return;
			}
			SetValNetwork(id, value);
		}

		// Запись порта в обход проверки авторитета. Нужна сетевому слою:
		// клиент обязан показать положение органов, которое держит хост.
		// Обычный SetVal для этого не годится — он намеренно молчит на
		// клиенте, чтобы локальная симуляция не спорила с сетью.
		private void SetValNetwork(string id, float value)
		{
			if (string.IsNullOrEmpty(id))
			{
				return;
			}
			FastPort port;
			if (fPorts.TryGetValue(id, out port))
			{
				port.Set(value);
			}
		}

		private string DescribeGaugePorts()
		{
			return "порты: ГР=" + ReadPort(grezPortId) + " УР=" + ReadPort(urPortId)
				+ " ТМ=" + ReadPort(tmPortId) + " ТЦ=" + ReadPort(tcPortId);
		}

		private string ReadPort(string id)
		{
			if (string.IsNullOrEmpty(id))
			{
				return "<не найден>";
			}
			return id + "=" + GetVal(id).ToString("F2");
		}

		// Главный резервуар: задать давление в обоих полях BrakeSystem.
		//
		// Сначала пробуем прямое обращение (поле публичное), а если тип вдруг
		// окажется свойством или полем в базовом классе — идём через
		// отражение. Отдельная попытка нужна потому, что сбой на ровном
		// месте уронил бы весь FixedUpdate, а pressures мы считаем в любом
		// случае: без этого падает и тормозная логика.
		private static FieldInfo s_mrUnsmoothedField;
		private static bool s_mrUnsmoothedTried;

		private void ApplyMainReservoir(float bar)
		{
			if (bs == null)
			{
				return;
			}
			bs.SetMainReservoirPressure(bar);
			if (!s_mrUnsmoothedTried)
			{
				s_mrUnsmoothedTried = true;
				s_mrUnsmoothedField = FindMrUnsmoothedField(bs.GetType());
			}
			if (s_mrUnsmoothedField == null)
			{
				return;
			}
			try
			{
				s_mrUnsmoothedField.SetValue(bs, bar);
			}
			catch (Exception e)
			{
				// Один раз сообщаем и больше не мучимся: если поле не пишется,
				// давление всё равно будет идти через SetMainReservoirPressure.
				s_mrUnsmoothedField = null;
				TE3Log.Write("SIM", "mainReservoirPressureUnsmoothed недоступно: " + e.GetType().Name);
			}
		}

		// Поле может лежать на самом BrakeSystem, а может быть унаследовано от
		// базового класса — тогда обычный GetField его не найдёт, и придётся
		// подниматься по иерархии.
		private static FieldInfo FindMrUnsmoothedField(Type type)
		{
			for (Type level = type; level != null && level != typeof(object); level = level.BaseType)
			{
				FieldInfo field = level.GetField("mainReservoirPressureUnsmoothed",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
				if (field != null && field.FieldType == typeof(float))
				{
					return field;
				}
			}
			return null;
		}

		// Обратное чтение несглаженного поля — только для отчёта. Позволяет
		// одним взглядом на лог понять, затирает ли ванильная симуляция наше
		// давление: если ПМ и ПМ2 разошлись, значит затирает.
		private float ReadMrUnsmoothed()
		{
			if (bs == null)
			{
				return -1f;
			}
			if (!s_mrUnsmoothedTried)
			{
				s_mrUnsmoothedTried = true;
				s_mrUnsmoothedField = FindMrUnsmoothedField(bs.GetType());
			}
			if (s_mrUnsmoothedField == null)
			{
				return -1f;
			}
			try
			{
				return (float)s_mrUnsmoothedField.GetValue(bs);
			}
			catch
			{
				return -1f;
			}
		}

		private void OnInteriorLoaded(GameObject interior)
		{
			Log("Интерьер загружен: " + (interior != null ? interior.name : "<null>"));
			wasInteriorLoaded = interior != null && car != null && car.loadedInterior != null;
			// Рычаг реверсора в новом интерьере стоит в нейтрали — возвращаем
			// сохранённое положение (KeepReverser) однократно, в ближайшем
			// окне и только пока рычаг не тронут.
			reverserRestoreUntil = Time.time + ReverserRestoreWindowS;
			reverserRestorePending = true;
		}

		// Только реально загруженный интерьер: префаб из бандла — не то же
		// самое, что живой объект кабины.
		private Transform GetLoadedInteriorRoot()
		{
			return car != null && car.loadedInterior != null ? car.loadedInterior.transform : null;
		}

		private static string PathOf(Transform t)
		{
			if (t == null)
			{
				return "<null>";
			}
			string path = t.name;
			Transform p = t.parent;
			int guard = 0;
			while (p != null && guard < 6)
			{
				path = p.name + "/" + path;
				p = p.parent;
				guard++;
			}
			return path;
		}
	}
}
