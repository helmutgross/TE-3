using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace TE3Logic
{
	// Доступ к портам SimulationFlow по TrainCar.
	//
	//Та же разборка, что в AlsnSystem и InstrumentLight, но вынесена отдельно:
	//третий экземпляр одинакового рефлекса в каждом компоненте — это три
	//места, где одна и та же ошибка придётся чинить трижды.
	public static class SimPortReader
	{
		private static readonly Dictionary<TrainCar, Dictionary<string, FastPort>> cache =
			new Dictionary<TrainCar, Dictionary<string, FastPort>>();

		// Тот же объект SimulationFlow, из которого собраны порты. Нужен не
		// для чтения значений, а ради события TickEvent: оно срабатывает
		// после того, как отработали все SimComponent секции. Только там
		// можно записать traction.TORQUE_IN так, чтобы ванильный
		// TransmissionFixedGear не затёр значение в том же кадре.
		private static readonly Dictionary<TrainCar, object> flows =
			new Dictionary<TrainCar, object>();

		// Возвращает порт или null. Пробует найти sim и построить карту портов;
		// пока sim не создан, возвращает null и повторяет попытку позже.
		public static bool TryGet(TrainCar car, string portId, out FastPort port)
		{
			port = null;
			if (car == null)
			{
				return false;
			}
			Dictionary<string, FastPort> ports;
			if (!cache.TryGetValue(car, out ports) || ports == null)
			{
				ports = Build(car);
				if (ports == null)
				{
					return false;
				}
				cache[car] = ports;
			}
			return ports.TryGetValue(portId, out port);
		}

		// Объект SimulationFlow секции или null. Кэш общий с картой портов,
		// поэтому пересборка поезда чистит оба разом.
		public static bool TryGetFlow(TrainCar car, out object flow)
		{
			flow = null;
			if (car == null)
			{
				return false;
			}
			object cached;
			if (flows.TryGetValue(car, out cached) && cached != null)
			{
				flow = cached;
				return true;
			}
			// Карта портов строится из того же flow, так что достаточно
			// один раз пройти Build: он положит flow в кэш сам.
			Dictionary<string, FastPort> ports;
			if (!cache.TryGetValue(car, out ports) || ports == null)
			{
				ports = Build(car);
			}
			return flows.TryGetValue(car, out flow) && flow != null;
		}

		// Вся карта портов секции. Нужна там, где имя порта заранее неизвестно:
		// выходных валов мотор-комплекта может быть несколько, и перебирать
		// их приходится по признаку в имени, а не по точному списку.
		public static Dictionary<string, FastPort> GetAll(TrainCar car)
		{
			if (car == null)
			{
				return null;
			}
			Dictionary<string, FastPort> ports;
			if (!cache.TryGetValue(car, out ports) || ports == null)
			{
				ports = Build(car);
				if (ports != null)
				{
					cache[car] = ports;
				}
			}
			return ports;
		}

		// Забыть разобранную карту: interior/ sim пересоздаются при пересборке
		// поезда, и старые порты ведут в никуда.
		public static void Forget(TrainCar car)
		{
			if (car != null)
			{
				cache.Remove(car);
				flows.Remove(car);
			}
		}

		// Вычистить записи уничтоженных вагонов. Ключ — TrainCar, сильная
		// ссылка: без чистки разобранные карты и SimulationFlow мёртвых
		// вагонов висят до конца сессии. Зовётся из тика (внутренний
		// троттлинг 5 с), дёшево: один проход по ключам без мёртвых.
		private static float lastPruneTime = -100f;

		public static void PruneDead()
		{
			if (Time.realtimeSinceStartup - lastPruneTime < 5f)
			{
				return;
			}
			lastPruneTime = Time.realtimeSinceStartup;
			PruneMap(cache);
			PruneMap(flows);
		}

		private static void PruneMap<T>(Dictionary<TrainCar, T> map)
		{
			List<TrainCar> dead = null;
			foreach (TrainCar key in map.Keys)
			{
				// Оператор Unity: уничтоженный вагон даёт true на == null.
				if (key == null)
				{
					if (dead == null)
					{
						dead = new List<TrainCar>();
					}
					dead.Add(key);
				}
			}
			if (dead != null)
			{
				for (int i = 0; i < dead.Count; i++)
				{
					map.Remove(dead[i]);
				}
			}
		}

		public static void ForgetAll()
		{
			cache.Clear();
			flows.Clear();
		}

		private static Dictionary<string, FastPort> Build(TrainCar car)
		{
			PruneDead();
			Component[] children = car.GetComponentsInChildren<Component>(true);
			Dictionary<string, FastPort> merged = null;
			foreach (Component child in children)
			{
				if (child == null)
				{
					continue;
				}
				PropertyInfo flowProp = child.GetType().GetProperty("SimulationFlow",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (flowProp == null)
				{
					continue;
				}
				object flow = null;
				try
				{
					flow = flowProp.GetValue(child, null);
				}
				catch (Exception ex)
				{
					TE3Log.Write("ПОРТ", "ОШИБКА чтения SimulationFlow: " + ex.Message);
					continue;
				}
				if (flow == null)
				{
					// Компонент с sim-объектом есть, но сам sim ещё не создан.
					continue;
				}
				object cachedFlow;
				if (flows.TryGetValue(car, out cachedFlow) && cachedFlow == flow)
				{
					continue;
				}
				flows[car] = flow;
				Dictionary<string, FastPort> parsed = Parse(flow);
				if (parsed != null)
				{
					if (merged == null)
					{
						merged = parsed;
					}
					else
					{
						foreach (KeyValuePair<string, FastPort> p in parsed)
						{
							if (!merged.ContainsKey(p.Key))
							{
								merged[p.Key] = p.Value;
							}
						}
					}
				}
			}
			return merged;
		}

		private static Dictionary<string, FastPort> Parse(object flow)
		{
			Dictionary<string, FastPort> ports =
				new Dictionary<string, FastPort>(StringComparer.OrdinalIgnoreCase);
			try
			{
				FieldInfo[] fields = flow.GetType().GetFields(
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (FieldInfo info in fields)
				{
					if (!typeof(IDictionary).IsAssignableFrom(info.FieldType))
					{
						continue;
					}
					if (!(info.GetValue(flow) is IDictionary dict))
					{
						continue;
					}
					foreach (DictionaryEntry entry in dict)
					{
						if (entry.Key == null || entry.Value == null)
						{
							continue;
						}
						PropertyInfo valueProp = entry.Value.GetType().GetProperty("Value");
						if (valueProp == null)
						{
							continue;
						}
						ports[entry.Key.ToString()] = new FastPort(entry.Value, valueProp);
					}
				}
			}
			catch (Exception ex)
			{
				TE3Log.Write("ПОРТ", "ОШИБКА разбора портов: " + ex.Message);
				return null;
			}
			TE3Log.Write("ПОРТ", "портов в sim=" + ports.Count);
			return ports;
		}
	}
}