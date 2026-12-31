using System;

namespace TE3Logic
{
	// Ступени ослабления поля тяговых двигателей.
	public enum FieldMode
	{
		PP = 0,
		OP1 = 1,
		OP2 = 2
	}

	// Паспортные тяговые характеристики тепловоза ТЭ-3.
	//
	// Источник — технические данные ТЭ-3 (2(3о-3о), ХЗТМ), в долях на одну
	// секцию, потому что источник даёт всё с префиксом «2×»:
	//
	//   служебная масса                 2 × 126 т
	//   дизель 2Д100                    2 × 1472 кВт (2000 л.с.) при 850 об/мин,
	//                                   максимум 1100 об/мин
	//   тяговый генератор МПТ-99/47     1350 кВт, 550 В, 2455 А, Umax 820 В
	//   ТЭД ЭДТ-200А                    6 × 206 кВт, 275 В, 815 А,
	//                                   номинал 550 об/мин, максимум 2200 об/мин
	//   соединение ТЭД                  по два последовательно в три параллельные ветви
	//   передаточное отношение          4,4118 (75:17)
	//   сила тяги длительного режима     2 × 20 200 кгс (198,1 кН) при 20 км/ч
	//   конструкционная скорость        100 км/ч
	//   сила тяги при конструкционной    2 × 2600 кгс
	//   скорости
	//
	// Считаем не по табличным «сила тяги», а по физике машины постоянного
	// тока, и тогда паспорт сходится сам собой. ТЭД — это двигатель
	// постоянного тока, у которого
	//
	//     E = kФ · Ф · ω        (противоЭДС, В)
	//     M = kФ · Ф · I        (момент, Н·м)
	//
	// Из номинала 275 В при 550 об/мин получаем kФ:
	//
	//     kФ = 275 / (2π · 550/60) = 4,7745 В·с/рад
	//
	// и сила тяги на колёсах при номинальном токе 815 А:
	//
	//     F = 6 · 815 · 4,7745 · 4,4118 / 0,525 = 196 177 Н
	//
	// Паспорт даёт 20 200 кгс = 198 129 Н. Расхождение 1 % — это и есть
	// доказательство, что редуктор, колёса и номинал ТЭД взяты верно:
	// табличные 20200 кгс и номинал 815 А описывают одну и ту же машину.
	// Дальше модель считает от тока, а не от таблицы, поэтому тяга,
	// напряжение, ток и поле остаются согласованы между собой и с тем,
	// что показывает HUD.
	public class TractionModel
	{
		// ---------------- Тепловоз (одна секция) ----------------
		public float MassTonnes = 126f;
		public int PoweredAxles = 6;
		// Диаметр колёс в источнике не указан, но он находится однозначно:
		// при 2200 об/мин ТЭД, редукторе 4,4118 и конструкционных 100 км/ч
		// радиус обязан быть 0,53 м. Отсюда 1050 мм.
		public float WheelDiameterMm = 1050f;
		public float GearRatio = 4.4118f;
		public float MaxSpeedKmh = 100f;
		// Потолок по сцеплению. При 126 т это 371 кН, то есть не ограничивает:
		// настоящий предел даёт ток ТЭД, 198 кН. Значение оставлено как
		// страховка на случай, если в поезде появится совсем лёгкий состав.
		public float AdhesionCoefficient = 0.33f;

		// КПД зубчатой передачи. ТЭД выдаёт 206 кВт на валу, дальше идёт
		// редуктор и потери в подшипниках.
		public float GearEfficiency = 0.97f;

		// ---------------- Дизель и контроллер ----------------
		public float DieselRatedPowerKw = 1472f;
		public float DieselIdlePowerKw = 60f;
		public float EngineRpmMax = 850f;
		public float EngineRpmIdle = 400f;
		public float EngineRpmOverspeed = 1100f;
		public int ControllerPositions = 16;

		// Контроллер КВ-16А-12: 8 рабочих частот дизеля, переключение каждую
		// вторую позицию (вики/Синенко-Заславский). Края известны точно:
		// 400 об/мин на 1-й, 850 на 15-16-й. Середины в источниках не найдены —
		// линейная интерполяция, честно помечено допущением.
		public readonly float[] DieselSpeedSteps =
			{ 400f, 464f, 529f, 593f, 657f, 721f, 786f, 850f };

		// Нечётные позиции: те же обороты, что у следующей чётной, но
		// уменьшенное возбуждение генератора. Точный коэффициент в источниках
		// не найден — допущение 0,75, крутилка наружу для настройки по логам.
		public float OddNotchPowerShare = 0.75f;

		// ---------------- Генератор МПТ-99/47 ----------------
		public float GeneratorRatedVoltageV = 550f;
		public float GeneratorContinuousCurrentA = 2455f;
		public float GeneratorMaxVoltageV = 820f;
		public float GeneratorShortTimeCurrentA = 4000f;

		// ---------------- ТЭД ЭДТ-200А ----------------
		public int MotorCount = 6;
		public float MotorPowerKwEach = 206f;
		public float MotorRatedVoltageV = 275f;
		public float MotorRatedCurrentA = 815f;
		public float MotorRatedRpm = 550f;
		public float MotorMaxRpm = 2200f;
		// Сопротивление якоря одного ТЭД, Ом.
		//
		// Нужно, чтобы напряжение на стоянке не было нулевым при ненулевом
		// токе. На стоянке противоЭДС равна нулю, и всё нужное генератору
		// напряжение — это падение в сопротивлении: U = I · R. Без этого
		// члена напряжение на позициях I..XVI встаёт в ноль и не растёт с
		// позицией, то есть ровно то, чего быть не должно.
		//
		// 0,15 Ом для класса ЭДТ-200А даёт на номинале 815 · 0,15 = 122 В,
		// то есть меньше половины номинальных 275 В, а остаток добирается
		// противоЭДС по мере разгона. Игра своё сопротивление отдаёт в
		// порту tm.SINGLE_MOTOR_EFFECTIVE_RESISTANCE; если он окажется
		// правдоподобным, его можно взять оттуда вместо этой константы.
		public float MotorArmatureResistanceOhm = 0.15f;
		// По два ТЭД последовательно в ветви, ветвей три.
		public int MotorsSeriesPerBranch = 2;
		public int MotorParallelBranches = 3;

		// ---------------- Тяга ----------------
		// Fк длительного режима: 20 200 кгс. Кгс — это килограмм-сила,
		// то есть 9,80665 Н, а не 10.
		public float ConstantForceN = 20200f * 9.80665f;
		// Скорость длительного режима по паспорту.
		public float LongDurationSpeedKmh = 20f;

		// ---------------- Ослабление поля ----------------
		public float FieldPP = 1.00f;
		public float FieldOP1 = 0.53f;
		public float FieldOP2 = 0.38f;
		// Гистерезис обратного перехода, км/ч: без него поле дрожит на
		// границе переключения.
		public float FieldHysteresisKmh = 2.5f;

		// ---------------- Батарея и цепи управления ----------------
		public float BatChargeStartA = 45f;
		public float BatChargeIdleA = 5f;
		public float BatChargeTau = 240f;
		// Как быстро ток заряда вырастает после запуска дизеля. Раньше он
		// прыгал сразу на стартовый (45 А), теперь поднимается из нуля.
		public float BatChargeRiseTau = 3f;
		public float CtrlVoltageIdleV = 75f;
		public float CtrlVoltageMaxV = 80f;

		// ---------------- Производные величины ----------------

		public float WheelRadiusM
		{
			get { return WheelDiameterMm / 2000f; }
		}

		// Машина постоянного тока: kФ в В·с/рад, из номинала 275 В @ 550.
		public float MotorFluxConstant
		{
			get
			{
				float w = MotorRatedRpm * 2f * (float)Math.PI / 60f;
				return w > 0.01f ? MotorRatedVoltageV / w : 0f;
			}
		}

		// Потолок напряжения на одном ТЭД: генератор выдаёт 820 В, в ветви
		// два ТЭД последовательно, значит на каждый приходится вдвое меньше.
		public float MotorVoltageCeilingV
		{
			get { return GeneratorMaxVoltageV / AtLeastOne(MotorsSeriesPerBranch); }
		}

		// Мощность на колёсах одной секции.
		//
		// Источник даёт ТЭД 206 кВт, 275 В и 815 А, но 275 × 815 = 224 кВт,
		// то есть datasheet сам себе противоречит на 9 %. Ставить 206 кВт
		// означало бы порвать паспортную связку «ток 815 А -> Fк 20200 кгс»,
		// а она проверяется напрямую: 6 × 815 А через kФ и редуктор дают
		// 196,2 кН против паспортных 198,1 кН. Поэтому мощность считаем из
		// тока и напряжения — 224 кВт на ТЭД — и получаем 1304 кВт на
		// колёсах секции с учётом КПД редуктора.
		public float WheelPowerMaxW
		{
			get
			{
				// Вольты × амперы уже дают ватты, домножать на 1000 нельзя.
				return MotorCount * MotorRatedVoltageV * MotorRatedCurrentA
					* GearEfficiency;
			}
		}

		// Момент на валу ТЭД при номинальном токе и полном поле, Н·м.
		public float MotorTorqueAtRatedNm
		{
			get { return MotorRatedCurrentA * MotorFluxConstant; }
		}

		// Сила тяги на колёсах при номинальном токе всех ТЭД и полном поле,
		// Н. Это Fк по паспорту, посчитанное электрически.
		public float ForceAtRatedCurrentN
		{
			get
			{
				float r = WheelRadiusM;
				if (r < 0.01f)
				{
					return 0f;
				}
				return MotorCount * MotorTorqueAtRatedNm * GearRatio / r;
			}
		}

		// Потолок тяги на ослабленном поле. Момент M = kФ · Ф · I, поэтому
		// при том же предельном токе ослабленное поле даёт пропорционально
		// меньший момент. Это цена ступени поля: на ОП1 тяга упирается в
		// 104 кН, на ОП2 в 74,6 кН, и выше эти ступени тянуть уже не могут.
		public float ForceCeilingForField(FieldMode field)
		{
			return ForceAtRatedCurrentN * FieldFactor(field);
		}

		// Обороты ТЭД, при которых напряжение на нём доходит до потолка
		// генератора при данном поле. Дальше расти можно только ослаблением.
		public float MotorRpmAtVoltageCeiling(FieldMode field)
		{
			float kf = MotorFluxConstant * FieldFactor(field);
			if (kf < 0.0001f)
			{
				return MotorMaxRpm;
			}
			float w = MotorVoltageCeilingV / kf;
			float rpm = w * 60f / (2f * (float)Math.PI);
			return rpm < MotorMaxRpm ? rpm : MotorMaxRpm;
		}

		// Обороты ТЭД на 1 км/ч.
		//
		// Паспортная геометрия даёт 22,29 (редуктор 4,4118, колесо 1050 мм),
		// но игра считает иначе. TractionMotor.cs:366 — это
		//
		//   tmRpm = wheelRpmReader.Value * gearRatioReader.Value
		//
		// и на ТЭ-3 из лога устойчиво выходит 18,4..18,9, то есть на 20 %
		// меньше паспортного. Проверено по парам «скорость — обороты»
		// на поз.16: v=15,3 → 288 (18,82), v=24,0 → 444 (18,50).
		//
		// Из-за этого расхождения все скорости, полученные делением
		// паспортных оборотов на 22,29, были занижены на 17 %: переход на
		// ОП1 при пороге 820 об/мин модель считала на 36,8 км/ч, а игра
		// включает его на 44,3 км/ч. Из-за того же модель не доходила до
		// ослабления поля (максимум сессии 42 км/ч = 777 об/мин при пороге
		// 820) и получала потолок по моторам 98,7 км/ч вместо 118,9.
		//
		// Поэтому коэффициент берётся измерением: ApplyTraction скармливает
		// модели штатные обороты ТЭД и фактическую скорость. Геометрия
		// остаётся запасным вариантом, пока поезд ещё не движется.
		public float MotorRpmPerKmh
		{
			get
			{
				if (measuredMotorRpmPerKmh > 1f)
				{
					return measuredMotorRpmPerKmh;
				}
				float r = WheelRadiusM;
				if (r < 0.01f)
				{
					return 0f;
				}
				return (60f / (2f * (float)Math.PI)) * (1f / 3.6f) / r * GearRatio;
			}
		}

		// Масштаб общий для всех секций поезда, а не свой у каждой.
		//
		// Величина относится к конструкции тягового привода, а не к секции,
		// и общая доказала это на логе: секции, идущие в одной MU-группе,
		// стояли на одной скорости, но одна показывала U_ТЭД=241 В, а другая
		// 289 В при 25,5 и 26,0 км/ч. Разница ровно 20 % — это отношение
		// паспортной геометрии 22,29 к измеренным 18,9. Одна секция
		// измерила масштаб, а вторая осталась на запасном значении, и
		// приборы у соседних локомотивов расходились на пятую часть шкалы.
		private static float measuredMotorRpmPerKmh;

		// Измеренный масштаб, 0 — пока измерений не было.
		public static float MeasuredMotorRpmPerKmh
		{
			get { return measuredMotorRpmPerKmh; }
		}

		// Запомнить измеренный масштаб «обороты ТЭД на 1 км/ч».
		// Возвращает true, если величина заметно ушла, то есть пересчёт
		// скоростей имеет смысл. Усреднение нужно, чтобы один кадр с
		// проскальзыванием или переходным процессом не увёл калибровку.
		public bool LearnMotorRpmPerKmh(float motorRpm, float kmh)
		{
			// NaN/Inf на входе (мёртвый порт, деление на ноль выше по цепочке)
			// прошло бы все сравнения «< / >» как ложное и отравило
			// статическую калибровку навсегда для всех секций.
			if (float.IsNaN(motorRpm) || float.IsInfinity(motorRpm)
				|| float.IsNaN(kmh) || float.IsInfinity(kmh))
			{
				return false;
			}
			if (kmh < 5f || motorRpm < 50f)
			{
				return false;
			}
			float sample = motorRpm / kmh;
			if (sample < 5f || sample > 60f)
			{
				return false;
			}
			if (measuredMotorRpmPerKmh > 1f)
			{
				float blended = measuredMotorRpmPerKmh * 0.95f + sample * 0.05f;
				bool changed = Math.Abs(blended - measuredMotorRpmPerKmh) > 0.05f;
				measuredMotorRpmPerKmh = blended;
				return changed;
			}
			measuredMotorRpmPerKmh = sample;
			return true;
		}

		// Максимальная скорость по оборотам ТЭД: 2200 об/мин при редукторе
		// 4,4118 и колёсах 1050 мм дают 98,7 км/ч — те же конструкционные
		// 100 км/ч, округлённые.
		public float MaxSpeedByMotorKmh
		{
			get
			{
				float perKmh = MotorRpmPerKmh;
				return perKmh > 0.01f ? MotorMaxRpm / perKmh : MaxSpeedKmh;
			}
		}

		// Скорость, до которой на каждой ступени поля держится полное
		// напряжение генератора. Это 820 об/мин ТЭД при ПП, дальше в 1/Ф раз
		// больше: ослабленное поле набирает то же напряжение на больших
		// оборотах мотора.
		//
		// Скорость получается делением оборотов на MotorRpmPerKmh, то есть
		// по игровому масштабу. Раньше здесь стоял обратный пересчёт через
		// редуктор и радиус колеса, и он давал 36,8 км/ч при паспортной
		// геометрии, тогда как штатный SimulateTransition переключает ПП на
		// ОП1 по тем же 820 об/мин, то есть на 44,3 км/ч по игре. Тяга
		// гасилась не там, где гасилось поле.
		public float TopSpeedForField(FieldMode field)
		{
			float perKmh = MotorRpmPerKmh;
			return perKmh > 0.01f
				? MotorRpmAtVoltageCeiling(field) / perKmh
				: MaxSpeedKmh;
		}

		// Граница перехода ПП -> ОП1: скорость, на которой полного поля
		// перестаёт хватать напряжения генератора.
		public float BaseSpeedKmh
		{
			get { return TopSpeedForField(FieldMode.PP); }
		}

		// Фактическая масса секции в игре, кг. Паспортные 126 т — это масса
		// настоящей секции ТЭ-3, а игровой TE-3 вдвое легче (около 66 т на
		// секцию, 132 т на тепловоз). Сцепление и сопротивление надо считать
		// от фактической массы: на паспортных 126 т потолок по сцеплению
		// получается 407 кН и никогда не срабатывает, то есть модель вообще
		// не знает, что колёса могут забуксовать. На 66 т тот же коэффициент
		// даёт 214 кН — чуть выше Fк 196 кН, и тепловоз как раз может
		// сорвать сцепление на полной тяге, как настоящий.
		public float ActualSectionMassKg
		{
			get { return actualSectionMassKg > 1000f ? actualSectionMassKg : MassTonnes * 1000f; }
			set { actualSectionMassKg = value; }
		}

		private float actualSectionMassKg;

		public float AdhesionLimitN
		{
			get { return AdhesionCoefficient * ActualSectionMassKg * 9.81f; }
		}

		// Скорость, на которой токовое ограничение переходит в мощностное:
		// там, где Pк и Fк(из тока) пересекаются. При 126 т это 23,9 км/ч.
		// Паспорт называет скорость длительного режима 20 км/ч — это та же
		// точка, просто посчитанная по табличным 20 200 кгс, а не по току.
		public float SwitchSpeedKmh
		{
			get
			{
				return ForceAtRatedCurrentN > 1f
					? WheelPowerMaxW / ForceAtRatedCurrentN * 3.6f : MaxSpeedKmh;
			}
		}

		// ---------------- Рабочая точка ----------------

		// Тяга, напряжение на ТЭД и ток ТЭД должны считаться вместе: если
		// брать их по отдельности, получается расхождение. Например, ток из
		// момента на ОП1 даёт 919 А, а ток из мощности и напряжения 487 А,
		// и приборы показывают разное одно и то же. Поэтому считаем
		// одним куском, а напряжение, ток и момент выходят из тяги.
		public struct OperatingPoint
		{
			public float forceN;
			public float motorVoltsV;
			public float motorAmpsA;
			public float generatorVoltsV;
			public float generatorAmpsA;
			public float powerW;
			public FieldMode field;
		}

		public OperatingPoint Solve(float kmh, float demand, FieldMode field, int workingMotors)
		{
			float workingFraction = (float)workingMotors / MotorCount;
			OperatingPoint p;
			p.field = field;
			p.forceN = TractiveForceN(kmh, demand, field) * workingFraction;
			p.powerW = p.forceN * kmh / 3.6f;
			float perMotorW = workingMotors > 0 ? p.powerW / (GearEfficiency * workingMotors) : 0f;
			float speedMps = kmh / 3.6f;
			float switchMps = SwitchSpeedKmh / 3.6f;

			if (p.forceN < 1f)
			{
				// Тяги нет — нет и тока в ТЭД, а значит нет и напряжения на
				// них. Настоящий ТЭ-3 на нулевой позиции контроллера показывает
				// ноль: регулятор дизеля снимает возбуждение с тягового
				// генератора, и выпрямительная установка не выдаёт напряжения
				// на коллектор ТЭД.
				//
				// Раньше здесь стояло MotorRatedVoltageV, то есть 275 В, и
				// прибор показывал 550 В генератора при нулевой позиции
				// контроллера — в логе это была ровно половина всех строк на
				// поз.0 (196 строк U_gen=550 против 102 строк U_gen=0, и
				// ноль был только при незапущенном дизеле).
				p.motorVoltsV = 0f;
				p.motorAmpsA = 0f;
			}
			else if (speedMps <= switchMps)
			{
				// Режим постоянного тока: ток задаёт позиция контроллера, а
				// напряжение следует из силы и тока. Именно здесь тяга
				// независима от скорости, и приборы показывают полные 815 А.
				//
				// Напряжение здесь — это падение в сопротивлении ТЭД плюс
				// противоЭДС. На стоянке противоЭДС равна нулю, и остаётся
				// только падение, поэтому на I позиции напряжение небольшое,
				// а с ростом позиции растёт — как и должно быть.
				p.motorAmpsA = MotorRatedCurrentA * demand;
				if (p.motorAmpsA > MotorRatedCurrentA)
				{
					p.motorAmpsA = MotorRatedCurrentA;
				}
				float emf = MotorFluxConstant * FieldFactor(field) * MotorAngularSpeed(kmh);
				p.motorVoltsV = emf + p.motorAmpsA * MotorArmatureResistanceOhm;
			}
			else
			{
				// Режим постоянной мощности: напряжение идёт по противоЭДС,
				// ток падает по мере роста напряжения.
				float emf = MotorFluxConstant * FieldFactor(field)
					* MotorAngularSpeed(kmh);
				p.motorVoltsV = emf;
				p.motorAmpsA = emf > 1f ? perMotorW / emf : 0f;
				if (p.motorAmpsA > MotorRatedCurrentA)
				{
					p.motorAmpsA = MotorRatedCurrentA;
				}
			}
			if (p.motorVoltsV > MotorVoltageCeilingV)
			{
				p.motorVoltsV = MotorVoltageCeilingV;
			}
			if (p.motorVoltsV < 0f)
			{
				p.motorVoltsV = 0f;
			}
			if (p.motorAmpsA < 0f)
			{
				p.motorAmpsA = 0f;
			}
			// Напряжение генератора. Вся тяговая цепь у ТЭ-3 постоянного тока,
			// поэтому в нагрузку U_ген = 2 · U_ТЭД.
			//
			// Нижней отсечки здесь больше нет, и это главное. У ТЭ-3 тяговый
			// генератор синхронный, питается он через выпрямительную
			// установку, а его возбуждение регулирует регулятор дизеля по
			// позиции контроллера. На нулевой позиции возбуждение снято, и
			// генератор не выдаёт напряжения вовсе. Раньше здесь стояло
			//
			//   if (genV < GeneratorRatedVoltageV) genV = GeneratorRatedVoltageV;
			//
			// то есть напряжение не могло опуститься ниже 550 В, и прибор
			// показывал 550 В почти всё время: до 24 км/ч, пока расчётное
			// U_ТЭД не превышало 275 В, плато было ровным, а потом напряжение
			// разом уходило вверх. На настоящей машине такого плато нет —
			// напряжение растёт с позиции контроллера с самой первой.
			float genV = 2f * p.motorVoltsV;
			p.generatorVoltsV = genV > GeneratorMaxVoltageV
				? GeneratorMaxVoltageV : genV;
			p.generatorAmpsA = TotalMotorCurrent(p.motorAmpsA) * workingFraction;
			return p;
		}

		// Ток одного ТЭД из мощности на его валу и напряжения на нём.
		public float MotorAmps(float powerW, float motorVoltsV)
		{
			if (motorVoltsV < 1f)
			{
				return 0f;
			}
			float amps = powerW / (GearEfficiency * MotorCount * motorVoltsV);
			return amps > MotorRatedCurrentA ? MotorRatedCurrentA : (amps < 0f ? 0f : amps);
		}

		private static float AtLeastOne(int value)
		{
			return value > 0 ? value : 1f;
		}

		// ---------------- Характеристика ----------------

		// Позиция контроллера из положения дросселя: 0 — выключено,
		// 1 — холостой ход, 16 — полная тяга.
		//
		// Дроссель в кабине двигает кто-то со стороны игры, своего крана
		// главной рукоятки у мода нет, поэтому мы квантуем то, что есть.
		public int NotchFromThrottle(float throttle)
		{
			if (ControllerPositions < 2 || throttle <= 0.001f)
			{
				return 0;
			}
			float t = throttle > 1f ? 1f : throttle;
			int notch = (int)Math.Round(t * ControllerPositions, MidpointRounding.AwayFromZero);
			return notch > ControllerPositions ? ControllerPositions : notch;
		}

		// Доля мощности от 0 до 1 для позиции контроллера.
		//
		// Ступени — как у КВ-16А-12: чётные позиции дают полную ступень
		// (k/8), нечётные — те же обороты дизеля, но сниженное возбуждение
		// генератора (между соседними ступенями, доля OddNotchPowerShare).
		// Монотонность: 1→0,094, 2→0,125 ... 15→0,969, 16→1,0.
		//
		// Позиция 1 обязана давать тягу. Раньше здесь стояло (n-1)/15, из-за
		// чего первая позиция давала ровно ноль, и в логе это было видно
		// буквально:
		//
		//   [ТЯГА] поз=1/16 ... M=0.0 кН·м (цель 0.0) F=0.0 кН U_ТЭД=275 В
		//
		// То есть контроллер отдавал 15 рабочих положений вместо 16, а на
		// первой позиции тяги не было вовсе, и тепловоз не трогался с места.
		// Нулевая тяга у контроллера одна — позиция 0, это отключение.
		//
		// 1/16 от номинала — это 51 А на ТЭД и 12,3 кН на секцию. Сопротивление
		// по bogie.cs:540 у ТЭ-3 получается порядка 1,3 кН на тележку, то
		// есть 2,6 кН на секцию, так что 12,3 кН состав из двух секций
		// тронет уверенно.
		public float DemandForNotch(int notch)
		{
			if (ControllerPositions < 1)
			{
				return 0f;
			}
			if (notch <= 0)
			{
				return 0f;
			}
			if (notch > ControllerPositions)
			{
				notch = ControllerPositions;
			}
			int speed = (notch + 1) / 2;
			if (speed < 1)
			{
				speed = 1;
			}
			if (speed > 8)
			{
				speed = 8;
			}
			if ((notch & 1) == 0)
			{
				return (float)speed / 8f;
			}
			return ((float)(speed - 1) + OddNotchPowerShare) / 8f;
		}

		// Обороты дизеля на позиции контроллера: 8 ступеней, пары позиций
		// (1,2)->400 ... (15,16)->850. Раньше делили линейно n/16, из-за чего
		// XV и XVI давали оба 850 об/мин лишь случайно верно, а середины
		// не совпадали с реальными переключениями КВ.
		public float DieselRpmForNotch(int notch)
		{
			if (ControllerPositions < 1)
			{
				return EngineRpmIdle;
			}
			if (notch <= 0)
			{
				return EngineRpmIdle;
			}
			int capped = notch > ControllerPositions ? ControllerPositions : notch;
			int speed = (capped + 1) / 2;
			if (speed < 1)
			{
				speed = 1;
			}
			if (speed > DieselSpeedSteps.Length)
			{
				speed = DieselSpeedSteps.Length;
			}
			return DieselSpeedSteps[speed - 1];
		}

		// Мощность дизеля на позиции контроллера, кВт.
		public float DieselPowerForNotch(int notch)
		{
			float demand = DemandForNotch(notch);
			return DieselIdlePowerKw + (DieselRatedPowerKw - DieselIdlePowerKw) * demand;
		}

		// Мощность на колёсах, которую даёт позиция контроллера, Вт.
		public float WheelPowerForNotch(int notch)
		{
			float power = DieselPowerForNotch(notch) * 1000f * GearEfficiency;
			return power > WheelPowerMaxW ? WheelPowerMaxW : power;
		}

		// Требуемое поле на данной скорости: чтобы напряжение на ТЭД не
		// вышло за потолок генератора. Возвращает требуемую долю Ф.
		public float RequiredFieldFactor(float kmh)
		{
			float perKmh = MotorRpmPerKmh;
			if (perKmh < 0.01f)
			{
				return FieldPP;
			}
			float w = kmh * perKmh * 2f * (float)Math.PI / 60f;
			float kf = MotorFluxConstant;
			if (kf < 0.0001f || w < 0.001f)
			{
				return FieldPP;
			}
			return MotorVoltageCeilingV / (kf * w);
		}

		// Ступень поля по скорости с гистерезисом. Обратные переходы идут
		// на меньшей скорости, иначе поле дребезжит на границе.
		public FieldMode FieldModeForSpeed(float kmh, FieldMode current)
		{
			float hys = FieldHysteresisKmh;
			float topPP = TopSpeedForField(FieldMode.PP);
			float topOP1 = TopSpeedForField(FieldMode.OP1);
			if (current == FieldMode.PP)
			{
				return kmh >= topPP ? FieldMode.OP1 : FieldMode.PP;
			}
			if (current == FieldMode.OP1)
			{
				if (kmh >= topOP1)
				{
					return FieldMode.OP2;
				}
				return kmh <= topPP - hys ? FieldMode.PP : FieldMode.OP1;
			}
			return kmh <= topOP1 - hys ? FieldMode.OP1 : FieldMode.OP2;
		}

		public float FieldFactor(FieldMode mode)
		{
			if (mode == FieldMode.OP1)
			{
				return FieldOP1;
			}
			return mode == FieldMode.OP2 ? FieldOP2 : FieldPP;
		}

		// Угловая скорость ТЭД на данной скорости, рад/с.
		public float MotorAngularSpeed(float kmh)
		{
			return kmh * MotorRpmPerKmh * 2f * (float)Math.PI / 60f;
		}

		// Напряжение на одном ТЭД по противоЭДС, В. Считать напряжение и ток
		// порознь нельзя: на малой скорости тяга задаёт ток, а напряжение
		// следует из него, и наоборот. Авторитетный расчёт — Solve.
		public float MotorVoltage(float kmh, FieldMode field)
		{
			float emf = MotorFluxConstant * FieldFactor(field) * MotorAngularSpeed(kmh);
			if (emf > MotorVoltageCeilingV)
			{
				return MotorVoltageCeilingV;
			}
			return emf < 0f ? 0f : emf;
		}

		// Напряжение генератора: два ТЭД в ветви включены последовательно.
		public float GeneratorVoltage(float motorVoltage)
		{
			float v = motorVoltage * MotorsSeriesPerBranch;
			return v > GeneratorMaxVoltageV ? GeneratorMaxVoltageV : v;
		}

		// Ток одного ТЭД, А.
		//
		// Считаем из силы, а не из мощности: момент двигателя постоянного
		// тока M = kФ · Ф · I, поэтому ток определяется тягой и на стоянке
		// тоже полный — ровно так, как на настоящем тепловозе. Если считать
		// ток из P = F·v, то на нулевой скорости он обнулился бы, и тяга на
		// трогании была бы без тока.
		public float MotorCurrent(float speedKmh, float forceN, FieldMode field)
		{
			float denom = MotorCount * GearRatio * MotorFluxConstant * FieldFactor(field);
			if (denom < 0.0001f)
			{
				return 0f;
			}
			float r = WheelRadiusM;
			float amps = forceN * r / denom;
			return amps > MotorRatedCurrentA ? MotorRatedCurrentA : (amps < 0f ? 0f : amps);
		}

		// Суммарный ток ТЭД всех параллельных ветвей.
		public float TotalMotorCurrent(float motorAmps)
		{
			return MotorParallelBranches * motorAmps;
		}

		// Ток генератора: тяговые ветви плюс зарядка батареи.
		public float GeneratorCurrentA(float motorCurrentA, float batteryCurrentA)
		{
			float current = TotalMotorCurrent(motorCurrentA) + batteryCurrentA;
			return current > GeneratorShortTimeCurrentA ? GeneratorShortTimeCurrentA : current;
		}

		// Тяга на колёсах, Н.
		//
		// Четыре ограничения, и каждое означает своё:
		//   ток      — до 23,9 км/ч держим Fк = 20200 кгс, это номинал ТЭД;
		//   мощность — дальше постоянная мощность, сила падает как P/v;
		//   поле     — ослабление поля снижает момент при том же токе, и
		//              после 36,8 км/ч на ОП1 тяга упирается в 104 кН;
		//   сцепление — страховка сверху.
		//
		// Поле входит в модель не украшением, а через момент и напряжение:
		// на ОП1 и ОП2 до того же напряжения генератор доходит на меньших
		// оборотах мотора. Раньше поле входило в силу неверно, и на ТЭ-3 не
		// было ни одной настоящей ступени.
		public float TractiveForceN(float kmh, float demand, FieldMode field)
		{
			if (demand <= 0.001f)
			{
				return 0f;
			}
			float speedMps = kmh / 3.6f;
			if (speedMps < 0.01f)
			{
				speedMps = 0.01f;
			}
			float switchMps = SwitchSpeedKmh / 3.6f;

			// Ниже точки перехода тягу задаёт ток ТЭД: она почти не зависит
			// от скорости, поэтому все позиции контроллера различаются, и
			// делить мощность на скорость здесь нельзя — при v -> 0 это даёт
			// бесконечность и слипает все позиции выше первой.
			// Выше точки перехода тягу задаёт постоянная мощность.
			float force;
			if (speedMps <= switchMps)
			{
				force = ForceCeilingForField(field) * demand;
			}
			else
			{
				float powerW = WheelPowerMaxW * demand;
				force = powerW / speedMps;
			}

			// Паспортный потолок Fк.
			if (force > ConstantForceN)
			{
				force = ConstantForceN;
			}
			// Потолок по току мотора на текущем поле.
			float byCurrent = ForceCeilingForField(field);
			if (force > byCurrent)
			{
				force = byCurrent;
			}

			// За пределом каждой ступени поля напряжения генератора не
			// хватает: тяга идёт вниз пропорционально speed.
			float top = TopSpeedForField(field);
			if (top > 0.5f && kmh > top)
			{
				force *= top / kmh;
			}

			// Обороты ТЭД: за 2200 об/мин тяги нет.
			float motorLimit = MaxSpeedByMotorKmh;
			if (motorLimit > 0.5f && kmh > motorLimit)
			{
				force *= motorLimit / kmh;
			}

			// Плавный сход тяги в ноль на паспортных 100 км/ч.
			//
			// Раньше здесь стоял жёсткий return 0 при 100,51 км/ч: на
			// 100,50 модель ещё выдавала 44,2 кН, а на 100,51 ноль, и тяга
			// обрывалась скачком. После перехода на игровой масштаб оборотов
			// потолок по моторам поднялся до 118,9 км/ч, то есть до этой
			// отсечки поезд теперь реально доезжает, и обрыв стал бы виден
			// в игре. Сход идёт линейно на последних 15 % скорости, от 85
			// до 100 км/ч, и в ноль приходит ровно на паспортной скорости.
			float design = MaxSpeedKmh > 1f ? MaxSpeedKmh : motorLimit;
			float fadeStart = design * 0.85f;
			if (design > fadeStart && fadeStart > 0.5f && kmh > fadeStart)
			{
				force *= (design - kmh) / (design - fadeStart);
				if (force < 0f)
				{
					force = 0f;
				}
			}

			float adhesion = AdhesionLimitN;
			if (force > adhesion)
			{
				force = adhesion;
			}
			return force < 0f ? 0f : force;
		}

		// Ускорение с учётом сопротивления по Дэвису, м/с².
		public float Acceleration(float forceN, float kmh)
		{
			float mass = ActualSectionMassKg;
			float specific = 1.5f + 0.045f * kmh;
			float resistance = specific / 1000f * mass * 9.81f;
			return (forceN - resistance) / mass;
		}

		// Доля оборотов дизеля между холостым и рабочим максимумом. После
		// перевода дизеля на паспорт это ровно заполнение шкалы 400..850.
		public float RpmFraction(float dieselRpm)
		{
			float span = EngineRpmMax - EngineRpmIdle;
			return span > 1f ? Clamp01((dieselRpm - EngineRpmIdle) / span) : 0f;
		}

		// Нагрузка дизеля по оборотам: та же доля, что и у позиции
		// контроллера, потому что XV и XVI позиции дают одни и те же 850.
		public float TractionDemand(float dieselRpm)
		{
			return RpmFraction(dieselRpm);
		}

		// ---------------- Батарея и цепи управления ----------------

		public float BatteryChargeCurrent(float engineOnSeconds)
		{
			float t = engineOnSeconds < 0f ? 0f : engineOnSeconds;
			// Плавный подъём из нуля после запуска дизеля, затем медленный
			// сход к холостому току заряда по мере насыщения батареи.
			float rise = 1f - (float)Math.Exp(-t / BatChargeRiseTau);
			float decay = BatChargeIdleA
				+ (BatChargeStartA - BatChargeIdleA) * (float)Math.Exp(-t / BatChargeTau);
			return rise * decay;
		}

		public float ControlVoltage(float batteryCurrentA)
		{
			float span = BatChargeStartA - BatChargeIdleA;
			float k = span > 0f ? Clamp01((batteryCurrentA - BatChargeIdleA) / span) : 0f;
			return CtrlVoltageIdleV + (CtrlVoltageMaxV - CtrlVoltageIdleV) * k;
		}

		// ---------------- Синхронизация с симулятором ----------------

		// Игровые параметры машины. Раньше отсюда брались редуктор, холостые,
		// максимум оборотов и ток ТЭД, и модель переставала быть паспортной:
		// в игре выходило 315..950 об/мин вместо 400..850 и 1500 А вместо
		// 815 А. Теперь значения только запоминаются для отчёта, а модель
		// остаётся паспортной — иначе мы чиним тягу, подгоняя её под те же
		// префабы, которые тягу искажают.
		public float SimGearRatio;
		public float SimEngineRpmMax;
		public float SimEngineRpmIdle;
		public float SimMaxAmpsPerMotorA;
		public float SimWheelRadiusM;

		public void ConfigureFromSim(float gearRatio, float maxRpm, float idleRpmNormalized,
			float maxAmpsPerMotor, float generatorMaxVoltage, float generatorMaxAmps, float motorRpmMax)
		{
			SimGearRatio = gearRatio;
			SimEngineRpmMax = maxRpm;
			SimMaxAmpsPerMotorA = maxAmpsPerMotor;
			if (idleRpmNormalized > 0.01f && maxRpm > 100f)
			{
				SimEngineRpmIdle = idleRpmNormalized * maxRpm;
			}
		}

		public void SetSimWheelRadius(float radiusM)
		{
			SimWheelRadiusM = radiusM;
		}

		public string Describe()
		{
			return "паспорт ТЭ-3 (одна секция): масса=" + MassTonnes.ToString("F0") + " т"
				+ " редуктор=" + GearRatio.ToString("F4")
				+ " дизель=" + EngineRpmIdle.ToString("F0") + ".." + EngineRpmMax.ToString("F0")
				+ " об/мин (предел " + EngineRpmOverspeed.ToString("F0") + ")"
				+ " позиций=" + ControllerPositions
				+ " Fк=" + (ConstantForceN / 1000f).ToString("F1") + " кН при "
				+ LongDurationSpeedKmh.ToString("F0") + " км/ч"
				+ " (из тока " + (ForceAtRatedCurrentN / 1000f).ToString("F1") + " кН)"
				+ " Pк=" + (WheelPowerMaxW / 1000f).ToString("F0") + " кВт"
				+ " переход=" + SwitchSpeedKmh.ToString("F1") + " км/ч"
				+ " ТЭД=" + MotorCount + "×" + MotorRatedCurrentA.ToString("F0") + " А"
				+ " (" + MotorRatedVoltageV.ToString("F0") + " В @ "
				+ MotorRatedRpm.ToString("F0") + " об/мин, kФ=" + MotorFluxConstant.ToString("F3") + ")"
				+ " генератор=" + GeneratorRatedVoltageV.ToString("F0") + ".."
				+ GeneratorMaxVoltageV.ToString("F0") + " В, " + GeneratorContinuousCurrentA.ToString("F0") + " А"
				+ " поле ПП/ОП1/ОП2=" + FieldPP.ToString("F2") + "/" + FieldOP1.ToString("F2")
				+ "/" + FieldOP2.ToString("F2")
				+ " переходы поля=" + BaseSpeedKmh.ToString("F1") + "/"
				+ TopSpeedForField(FieldMode.OP1).ToString("F1") + " км/ч"
				+ " v_max=" + TopSpeedForField(FieldMode.OP2).ToString("F1") + " км/ч"
				+ " (по оборотам ТЭД " + MaxSpeedByMotorKmh.ToString("F1") + ")";
		}

		private static float Clamp01(float value)
		{
			if (value < 0f)
			{
				return 0f;
			}
			return value > 1f ? 1f : value;
		}
	}
}
