using DV.Wheels;
using UnityEngine;

namespace TE3Logic
{
	// Скорость тепловоза берётся ровно так, как её считает игра.
	//
	// Штатный источник — TractionPortsFeeder (DV.Simulation.Ports), который
	// кладёт в traction.WHEEL_SPEED_KMH_EXT_IN значение, читаемое игровым
	// спидометром. Формула там не «скорость кузова, умноженная на 3,6»:
	//
	//   float num = car.GetForwardSpeed();                    // :52
	//   if (Mathf.Abs(num) < 0.001f) num = 0f;
	//   float num2 = num * speedMsToWheelRpmConst;             // :57
	//   if (ac.wheelSlide > 0f)                                // :63-65
	//       num2 = Mathf.Lerp(num2, 0f, ac.wheelSlide);
	//   else if (wc.wheelslip > 0f)                            // :66-69
	//       num2 = Mathf.Lerp(num2, wc.OrientedMaxWheelslipRpm, wc.wheelslip);
	//   wheelRpm = Mathf.SmoothDamp(wheelRpm, num2, ref v, 0.2f, +inf, dt); // :71
	//   wheelSpeedKmhPort.ExternalValueUpdate(wheelRpm * wheelRpmToSpeedKmhConst); // :80
	//
	// Тут три вещи, которые нельзя потерять, иначе приборы разойдутся с
	// игровым спидометром:
	//
	// 1. Продольная проекция rb.velocity, а не rb.velocity.magnitude.
	//    На уклоне и в повороте модуль вектора больше продольной скорости.
	// 2. Пробуксовка и скольжение. Когда колёса буксуют, игра подмешивает в
	//    отдаваемое значение ориентировочные обороты пробуксовки, и
	//    спидометр показывает МЕНЬШЕ фактической скорости кузова. Это не
	//    ошибка прибора, а честная обратная связь: локомотив буксует и едет
	//    медленнее, чем кузов позволяет.
	// 3. SmoothDamp на 0,2 с. Мгновенная скорость прыгает, а прибор
	//    показывает сглаженную — так задумано в игре.
	//
	// Штатный фидер на этой секции молча умирает при инициализации
	// (TractionPortsFeeder.cs:43-47, Destroy(this)), после чего порт
	// навсегда остаётся нулём: в логе 122 раза «порт=0.0 кузов=49.6 км/ч».
	// Поэтому мы считаем скорость сами, но ровно по этой формуле, и
	// отдаём её и в порт, и в приборы. Ничего придуманного.
	public sealed class VanillaSpeed
	{
		// Радиус колеса из типа вагона, м. Совпадает с тем, что берёт
		// TractionPortsFeeder:40 — car.carLivery.parentType.wheelRadius.
		private readonly float speedMsToWheelRpmConst;
		private readonly float wheelRpmToSpeedKmhConst;

		private float wheelRpm;
		private float wheelRpmRefVel;
		private float forwardSpeedMs;

		public VanillaSpeed(TrainCar car)
		{
			this.car = car;
			float radius = 0.7f;
			if (car != null && car.carLivery != null && car.carLivery.parentType != null)
			{
				float r = car.carLivery.parentType.wheelRadius;
				if (r > 0.01f)
				{
					radius = r;
				}
			}
			else
			{
				TE3Log.Write("СКОРОСТЬ", "не нашёл carLivery.parentType, "
					+ "беру wheelRadius=0.7 м как у WheelRotationBase");
			}
			WheelRadiusM = radius;
			float circumference = 2f * radius * Mathf.PI;
			speedMsToWheelRpmConst = 60f / circumference;
			wheelRpmToSpeedKmhConst = 1f / speedMsToWheelRpmConst * 3.6f;
		}

		public float WheelRadiusM { get; }

		// Продольная скорость кузова, м/с, со знаком. Это ровно то, что
		// фидер кладёт в FORWARD_SPEED_EXT_IN.
		public float ForwardSpeedMs => forwardSpeedMs;

		// Обороты колёс после сглаживания, об/мин. Это то, что уходит в
		// WHEEL_RPM_EXT_IN, и то, на что смотрят смазочные точки и
		// Lubricator в ванильном моде.
		public float WheelRpm => wheelRpm;

		// Разовый отчёт: почему берём dot, а не GetForwardSpeed().
		private bool diagnosed;
		public void Diagnose()
		{
			if (diagnosed || car == null || car.rb == null)
			{
				return;
			}
			diagnosed = true;
			Vector3 v = car.rb.velocity;
			float vanilla = car.GetForwardSpeed();
			float dot = Vector3.Dot(v, car.transform.forward);
			TE3Log.Write("СКОРОСТЬ", "разбор скорости: |v|=" + v.magnitude.ToString("F2")
				+ " м/с, GetForwardSpeed()=" + vanilla.ToString("F3")
				+ " м/с, dot(v,forward)=" + dot.ToString("F3")
				+ " м/с, масштаб=" + car.transform.localScale.ToString("F3")
				+ " => берём dot, иначе модель держит полную мощность и локомотив"
				+ " разгоняется выше паспортных 96,8 км/ч");
		}


		// Пробуксовка, 0..1. Нужна только для лога: расхождение приборов
		// и спидометра при ненулевой пробуксовке — это ожидаемо.
		public float Wheelslip
		{
			get
			{
				if (car == null)
				{
					return 0f;
				}
				AdhesionController ac = car.adhesionController;
				if (ac == null)
				{
					return 0f;
				}
				float slip = ac.wheelSlide;
				if (slip <= 0f && ac.wheelslipController.IsSome(out WheelslipController wc))
				{
					slip = wc.wheelslip;
				}
				return slip;
			}
		}

		private readonly TrainCar car;

		// TrainCar.GetForwardSpeed() — это
		//   transform.InverseTransformDirection(rb.velocity).z
		// InverseTransformDirection делит на масштаб трансформа, а у
		// префаба ТЭ-3 этот масштаб не единичный. На прошлом заезде
		// GetForwardSpeed() давал ≈0 при настоящих 110 км/ч: модель всю
		// поездку считала, что тепловоз стоит, и держала полную мощность —
		// отсюда 110 км/ч при паспортных 96,8.
		//
		// Поэтому берём то же самое, но без масштаба:
		//   dot(rb.velocity, transform.forward)
		// Это ровно то значение, которое GetForwardSpeed() вернула бы при
		// масштабе 1. Формула фидера дальше — ванильная, без изменений.
		private float ForwardSpeed()
		{
			if (car == null || car.rb == null || car.transform == null)
			{
				return 0f;
			}
			return Vector3.Dot(car.rb.velocity, car.transform.forward);
		}

		// Полный повтор TractionPortsFeeder.Tick. Возвращает скорость в
		// км/х в том виде, в каком её показывает спидометр игры.
		public float Tick(float deltaTime)
		{
			if (car == null)
			{
				return 0f;
			}
			float num = ForwardSpeed();
			if (Mathf.Abs(num) < 0.001f)
			{
				num = 0f;
			}
			forwardSpeedMs = num;

			float num2 = num * speedMsToWheelRpmConst;
			AdhesionController adhesionController = car.adhesionController;
			if (adhesionController != null)
			{
				if (adhesionController.wheelSlide > 0f)
				{
					num2 = Mathf.Lerp(num2, 0f, adhesionController.wheelSlide);
				}
				else if (adhesionController.wheelslipController.IsSome(out WheelslipController wc)
					&& wc.wheelslip > 0f)
				{
					num2 = Mathf.Lerp(num2, wc.OrientedMaxWheelslipRpm, wc.wheelslip);
				}
			}

			wheelRpm = Mathf.SmoothDamp(wheelRpm, num2, ref wheelRpmRefVel, 0.2f,
				float.PositiveInfinity, deltaTime);

			float num3 = Mathf.Abs(wheelRpm);
			if (num3 < 0.01f && num3 > 0f && num2 == 0f)
			{
				wheelRpm = 0f;
				wheelRpmRefVel = 0f;
			}
			return wheelRpm * wheelRpmToSpeedKmhConst;
		}

		// Есть ли смысл вообще брать порт на себя: если кто-то уже пишет
		// в него живые данные, не мешаем.
		public static bool PortLooksAlive(float portKmh, float bodyKmh)
		{
			const float DeadKmh = 1f;
			return Mathf.Abs(portKmh) > DeadKmh || bodyKmh <= DeadKmh;
		}
	}
}
