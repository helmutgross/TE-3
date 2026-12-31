using System;
using System.Reflection;
using UnityEngine;

namespace TE3Logic
{
	// Предохранитель тяги: подписывается на TickEvent симуляции и
	// логирует, когда все ветви ТЭД мертвы. Фактическое обнуление момента
	// делается в Harmony-постфиксе TractionMotorSet.Tick (после
	// SimulateTorque(), до TransmissionFixedGear). TickEvent срабатывает
	// после отработки всех SimComponent, поэтому прямая запись в порт там
	// бесполезна — момент уже ушёл на колёса.
	public class Te3TractionKillSwitch : MonoBehaviour
	{
		private const string LogTag = "ТЯГА";

		private TrainCar car;
		private object flow;
		private EventInfo flowTickEvent;
		private Action tickHandler;
		private bool tickHooked;
		private float lastHookAttempt = -100f;
		private bool zeroLogged;

		public static void Attach(TrainCar target)
		{
			if (target == null || target.GetComponent<Te3TractionKillSwitch>() != null)
			{
				return;
			}
			target.gameObject.AddComponent<Te3TractionKillSwitch>();
		}

		private void Awake()
		{
			car = GetComponent<TrainCar>();
		}

		private void OnDestroy()
		{
			UnhookTick();
		}

		private void Update()
		{
			if (car == null)
			{
				return;
			}
			if (!tickHooked && Time.time - lastHookAttempt >= 1f)
			{
				lastHookAttempt = Time.time;
				EnsureTickHook();
			}
		}

		private void EnsureTickHook()
		{
			if (tickHooked)
			{
				return;
			}
			object candidate;
			if (!SimPortReader.TryGetFlow(car, out candidate) || candidate == null)
			{
				return;
			}
			EventInfo evt = candidate.GetType().GetEvent("TickEvent",
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (evt == null)
			{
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
				TE3Log.Write(LogTag, "TickEvent подключён (kill switch)");
			}
			catch (Exception ex)
			{
				TE3Log.Write(LogTag, "TickEvent не подписался: " + ex.GetType().Name);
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
					TE3Log.Write(LogTag, "TickEvent не отписался: " + ex.GetType().Name);
				}
			}
			flow = null;
			flowTickEvent = null;
			tickHandler = null;
			tickHooked = false;
		}

		private void OnSimTick()
		{
			// Система отказов удалена: этот заглушка больше не требуется.
		}
	}
}
