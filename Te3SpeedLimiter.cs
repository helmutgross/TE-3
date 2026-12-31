using System;
using System.Collections.Generic;
using DV.Simulation.Cars;
using UnityEngine;

namespace TE3Logic
{
	// Паспортный ограничитель скорости ТЭ-3 (100 км/ч, настраивается).
	//
	// Штатная цепь сама по себе скорости не ограничивает: в логе
	// 139 км/ч при оборотах ТЭД 2794 выше maxMotorRpm=2200. Возвращаем
	// знамённую тормозную силу по скорости кузова, чтобы отсечь разгон,
	// а не по буксующим колёсам.
	//
	// Характеристика — «мягкий упор»: от SpeedLimitStartKmh до предела
	// скорость гасится не скачком, а усилием, растущим по линейному
	// закону до SpeedLimitHoldForceN. Выше предела усилие держится на
	// максимуме.
	//
	// Компонент вешается на каждую секцию ТЭ-3 в TrainCar_Start_Patch.
	// Постфикс TractionMotorSet.Tick ищет секции через статический список
	// LiveSections и применяет тормоз к колёсам.
	public class Te3SpeedLimiter : MonoBehaviour
	{
		private const float LimiterTau = 0.25f;

		// Параметры по умолчанию; фактически берутся из Settings.
		private const float LimiterDefaultStartKmh = 97f;
		private const float LimiterDefaultHoldForceN = 90000f;

		// Ширина «рампы» между началом подтормаживания и полным усилием,
		// км/ч. Берётся как (предел − старт), минимум 2 км/ч.
		private const float MaxActiveForceN = 500f;

		private TrainCar car;
		private FastPort torqueOutPort;
		private FastPort gearPort;
		private FastPort workingMotorsPort;

		private bool registered;
		private bool active;
		private float forceN;

		// Живые секции с ограничителем скорости, найденные постфиксом
		// TractionMotorSet.Tick. Порядок не важен: каждая секция пишет
		// тормоз в свои собственные колёса.
		private static readonly List<Te3SpeedLimiter> liveSections =
			new List<Te3SpeedLimiter>();

		public static IList<Te3SpeedLimiter> LiveSections
		{
			get { return liveSections; }
		}

		public static void Attach(TrainCar target)
		{
			if (target == null || target.GetComponent<Te3SpeedLimiter>() != null)
			{
				return;
			}
			target.gameObject.AddComponent<Te3SpeedLimiter>();
		}

		private void Awake()
		{
			car = GetComponent<TrainCar>();
		}

		private void OnDestroy()
		{
			Unregister();
			liveSections.Remove(this);
		}

		private void Register()
		{
			if (registered)
			{
				return;
			}
			if (!liveSections.Contains(this))
			{
				liveSections.Add(this);
			}
			registered = true;
		}

		private void Unregister()
		{
			registered = false;
			liveSections.Remove(this);
		}

		private void ResolvePorts()
		{
			if (torqueOutPort != null && gearPort != null)
			{
				return;
			}
			if (car == null)
			{
				return;
			}
			SimPortReader.TryGet(car, "tm.TORQUE_OUT", out torqueOutPort);
			SimPortReader.TryGet(car, "transmission.GEAR_RATIO", out gearPort);
			SimPortReader.TryGet(car, "tm.WORKING_TRACTION_MOTORS", out workingMotorsPort);
		}

		// Обновление ограничителя. Вызывается из FixedUpdate секции.
		public void UpdateSpeedLimiter()
		{
			// Саморегистрация нужна на случай, если Start() у MonoBehaviour
			// отработал позже первых Tick: постфикс TractionMotorSet.Tick
			// ищет секции по этому списку.
			Register();
			ResolvePorts();

			active = false;
			if (car == null || car.rb == null || !Te3Net.SimulationSettings.SpeedLimitEnabled)
			{
				forceN = LowPass(forceN, 0f, LimiterTau, Time.fixedDeltaTime);
				return;
			}

			float limit = Te3Net.SimulationSettings.SpeedLimitKmh;
			float start = Te3Net.SimulationSettings.SpeedLimitStartKmh;
			float holdForce = Te3Net.SimulationSettings.SpeedLimitHoldForceN;
			if (limit <= start + 0.5f || holdForce <= 0f)
			{
				// Предел ниже старта разгона — формула вырождается;
				// считаем, что лимитер выключен.
				forceN = LowPass(forceN, 0f, LimiterTau, Time.fixedDeltaTime);
				return;
			}

			float along = Vector3.Dot(car.rb.velocity, car.transform.forward);
			float absSpeed = Mathf.Abs(along) * 3.6f;
			float over = absSpeed - start;              // 0 на пороге старта
			float rampWidth = Mathf.Max(2f, limit - start);
			float target = 0f;
			if (over <= 0f)
			{
				target = 0f;
			}
			else if (over >= rampWidth)
			{
				// Верхний предел достигнут (или пройдено): держим максимум —
				// жёстко режем и на спуске не даём разогнаться.
				target = holdForce;
			}
			else
			{
				// Линейный рост от старта до предела.
				target = over / rampWidth * holdForce;
			}

			// Знак тормоза: момент в tm.TORQUE_OUT берётся со знаком
			// «тяга вперёд», значит тормоз при движении вперёд — отрицательный.
			if (along >= 0f)
			{
				target = -target;
			}

			forceN = LowPass(forceN, target, LimiterTau, Time.fixedDeltaTime);
			active = Mathf.Abs(forceN) > MaxActiveForceN;
		}

		// Тормозная сила, которую запрашивает лимитер в этом кадре. Ноль,
		// если скорость в пределах паспортной или лимитер выключен.
		public float BrakeForceN
		{
			get { return active ? forceN : 0f; }
		}

		public bool IsActive
		{
			get { return active; }
		}

		// Применение тормоза из постфикса TractionMotorSet.Tick. Момент на
		// валу ТЭД: колёса должны получить F_торм × r, а редуктор сам
		// домножает момент своим передаточным.
		public void ApplySpeedLimiterTorque()
		{
			if (!Te3Net.IsAuthority || !Te3Net.LocomotiveHasOwner(car))
			{
				return;
			}
			if (!active || Mathf.Abs(forceN) < 1f)
			{
				return;
			}
			if (torqueOutPort == null || (workingMotorsPort != null && workingMotorsPort.Get() <= 0f))
			{
				return;
			}
			float gear = 1f;
			if (gearPort != null)
			{
				gear = Mathf.Max(gearPort.Get(), 1f);
			}
			float wheelR = 0.525f; // Паспортный радиус колеса ТЭ-3 (Ø1050 мм)
			torqueOutPort.Set(forceN * wheelR / gear);
		}

		// Экспоненциальное сглаживание, независимо от шага FixedUpdate.
		private static float LowPass(float shown, float target, float tau, float dt)
		{
			if (tau <= 0.0001f)
			{
				return target;
			}
			float k = 1f - Mathf.Exp(-dt / tau);
			return shown + (target - shown) * k;
		}
	}
}
