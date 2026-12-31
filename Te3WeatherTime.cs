using System;
using System.Reflection;
using UnityEngine;

namespace TE3Logic
{
	// Игровое время 0..24 (час суток) из драйвера погоды.
	//
	// Раньше каждому компоненту, которому нужен был час, приходилось заново
	// резолвить WeatherDriver: Te3HeadlightBeams держал свой рефлекс ради
	// ночного порога, предшественник этих часов (old/M62_Clock_Behavior.cs)
	// ходил через WeatherPresetManager.timeOfDay*24. Здесь — одно место на
	// всех: час нужен часам на щитке и ночному порогу света.
	//
	// Три пути чтения, по мере доступности:
	//   1. Свойство драйвера WeatherDriver.TimeOfDayHours (час 0..24);
	//   2. Метод драйвера GetTimeOfDayHours()/GetTimeOfDay() (час 0..24);
	//   3. Поле/свойство драйвера manager -> WeatherPresetManager.timeOfDay
	//      — нормализованные сутки 0..1, домножаем на 24 (путь старого М62).
	// Часы удерживают последнее игровое время, пока источник недоступен.
	public static class Te3WeatherTime
	{
		private const int CacheFrames = 5;
		private const float ResolveRetryS = 30f;

		private static bool resolved;
		private static Type driverType;
		private static Type presetManagerType;
		private static PropertyInfo instanceProp;
		private static UnityEngine.Object driver;

		// Источник 1: свойство часа на самом драйвере.
		private static PropertyInfo timeOfDayProp;

		// Источник 2: метод часа на драйвере.
		private static MethodInfo timeOfDayMethod;

		// Источник 3: менеджер пресетов погоды с нормализованным timeOfDay.
		private static MemberInfo managerMember;
		private static PropertyInfo presetTimeProp;

		private static float nextResolveTime;
		private static bool resolveFailedLogged;
		private static bool timePropsLogged;

		private static float cachedHours;
		private static float lastGameHours = 12f;
		private static int cacheFrame = -1;
		private static float nextTimePropDebug = -100f;

		// Час суток или false, если драйвер погоды недоступен (погода
		// отключена, мод Seasons, драйвер ещё не создан).
		public static bool TryHours(out float hours)
		{
			hours = 0f;
			// Время читают из LateUpdate (стрелки) и из тика света оба в
			// разных местах — кэшируем на несколько кадров: PropertyInfo
			// в каждом кадре ровно ни за чем, секундная точность не нужна.
			int frame = Time.frameCount;
			if (frame >= cacheFrame)
			{
				cacheFrame = frame + CacheFrames;
				float? value = ReadHours();
				cachedHours = value ?? -1f;
				if (value.HasValue)
					lastGameHours = value.Value;
			}
			if (cachedHours < 0f)
			{
				return false;
			}
			hours = cachedHours;
			return true;
		}

		// Час суток 0..24 с сохранением последнего показания часов.
		public static float Hours()
		{
			float hours;
			if (TryHours(out hours))
			{
				return hours;
			}
			if (!resolveFailedLogged)
			{
				resolveFailedLogged = true;
				TE3Log.Write("ПОГОДА", "драйвер погоды не читается, часы удерживают показание");
			}
			return lastGameHours;
		}

		private static float? ReadHours()
		{
			// The same world clock used by WorldTimeBasedEventProviderDV.
			var sky = TOD_Sky.Instance;
			if (sky != null && sky.Initialized && sky.Cycle != null)
			{
				float? hour = NormalizeHour(sky.Cycle.Hour);
				if (hour.HasValue)
					return hour;
			}

			// Повторяем резолв, пока не нашлось ни источника времени, ни
			// инстанса драйвера: драйвер появляется в сцене не сразу.
			if (!resolved || (!HasTimeSource() && Time.time >= nextResolveTime))
			{
				resolved = true;
				nextResolveTime = Time.time + ResolveRetryS;
				Resolve();
			}
			if (driver == null || !HasTimeSource())
			{
				return null;
			}
			try
			{
				if (timeOfDayProp != null)
				{
					object value = timeOfDayProp.GetValue(driver, null);
					if (value is float)
					{
						return NormalizeHour((float)value);
					}
					if (value is double)
					{
						return NormalizeHour((float)(double)value);
					}
				}
				if (timeOfDayMethod != null)
				{
					object value = timeOfDayMethod.Invoke(driver, null);
					if (value is float)
					{
						return NormalizeHour((float)value);
					}
					if (value is double)
					{
						return NormalizeHour((float)(double)value);
					}
				}
				if (presetTimeProp != null && managerMember != null)
				{
					object manager = managerMember is PropertyInfo
						? ((PropertyInfo)managerMember).GetValue(driver, null)
						: ((FieldInfo)managerMember).GetValue(driver);
					if (manager != null)
					{
						object value = presetTimeProp.GetValue(manager, null);
						// Нормализованные сутки 0..1 — приводим к часам.
						if (value is float)
						{
							return NormalizeHour((float)value * 24f);
						}
						if (value is double)
						{
							return NormalizeHour((float)((double)value * 24.0));
						}
					}
				}
			}
			catch (Exception)
			{
			}
			return null;
		}

		private static bool HasTimeSource()
		{
			return driver != null
				&& (timeOfDayProp != null || timeOfDayMethod != null || presetTimeProp != null);
		}

		// Диапазон 0..24: ровно 24 — это полночь следующего дня, сводим к 0.
		private static float? NormalizeHour(float hour)
		{
			if (float.IsNaN(hour) || hour < 0f || hour > 24f)
			{
				return null;
			}
			if (hour >= 24f)
			{
				hour = 0f;
			}
			return hour;
		}

		private static void Resolve()
		{
			try
			{
				if (driverType == null)
				{
					// Драйвер живёт в отдельной DV.WeatherSystem.dll:
					// ищем тип по всем загруженным сборкам, а не только в
					// Assembly-CSharp.
					foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
					{
						driverType = assembly.GetType("DV.WeatherSystem.WeatherDriver");
						if (driverType != null)
						{
							break;
						}
					}
				}
				if (driverType == null)
				{
					// Точного имени нет: ищем подходящие типы по всем
					// сборкам — имя сборки или класса могло измениться.
					FindDriverTypeBySuffix();
				}
				if (driverType == null)
				{
					LogOnce("тип WeatherDriver не найден ни в одной сборке");
					return;
				}
				if (driver == null)
				{
					driver = FindInstance();
					if (driver == null)
					{
						return;
					}
				}
				ResolveTimeSource();
			}
			catch (Exception ex)
			{
				TE3Log.Write("ПОГОДА", "ОШИБКА разбора драйвера погоды: " + ex.Message);
			}
		}

		private static void ResolveTimeSource()
		{
			if (timeOfDayProp == null && timeOfDayMethod == null && presetTimeProp == null)
			{
				// Источник 1 — свойство с часом 0..24.
				timeOfDayProp = driverType.GetProperty("TimeOfDayHours",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
					?? driverType.GetProperty("TimeOfDay",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
					?? driverType.GetProperty("Hour",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
					?? driverType.GetProperty("timeOfDay",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			if (timeOfDayMethod == null && timeOfDayProp == null)
			{
				// Источник 2 — метод с часом 0..24.
				timeOfDayMethod = driverType.GetMethod("GetTimeOfDayHours",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
					?? driverType.GetMethod("GetTimeOfDay",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
					?? driverType.GetMethod("GetHour",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			if (presetTimeProp == null && presetManagerType != null)
			{
				// Источник 3 — менеджер пресетов, как у старого М62.
				managerMember = driverType.GetProperty("manager",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
					?? (MemberInfo)driverType.GetField("manager",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				presetTimeProp = presetManagerType.GetProperty("timeOfDay",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
					?? presetManagerType.GetProperty("TimeOfDay",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			if (!HasTimeSource())
			{
				// Ни один путь не подошёл — дампим всё, что есть на типе,
				// чтобы по логу подобрать актуальное имя.
				LogOnce("источник времени не найден, дампирую члены типа");
				LogTimeProperties(driverType);
			}
		}

		private static UnityEngine.Object FindInstance()
		{
			try
			{
				// Инстанс синглтона: у драйвера базовый тип
				// SingletonBehaviour<WeatherDriver>, статическое Instance — в нём.
				Type baseType = driverType.BaseType;
				if (baseType != null)
				{
					instanceProp = baseType.GetProperty("Instance",
						BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
					if (instanceProp != null)
					{
						object instance = instanceProp.GetValue(null, null);
						if (instance is UnityEngine.Object)
						{
							return (UnityEngine.Object)instance;
						}
					}
				}
			}
			catch (Exception)
			{
			}
			try
			{
				// Запасной путь: драйвер висит на объекте сцены.
				return UnityEngine.Object.FindObjectOfType(driverType);
			}
			catch (Exception)
			{
				return null;
			}
		}

		// Ищет тип драйвера погоды по хвосту имени класса, если полное имя
		// DV.WeatherSystem.WeatherDriver не существует в сборке. В лог
		// пишет все найденные кандидаты — по ним видно актуальное имя.
		private static void FindDriverTypeBySuffix()
		{
			try
			{
				System.Text.StringBuilder found = new System.Text.StringBuilder();
				foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
				{
					Type[] types;
					try
					{
						types = assembly.GetTypes();
					}
					catch (Exception)
					{
						// ReflectionTypeLoadException — часть типов недоступна.
						continue;
					}
					foreach (Type type in types)
					{
						if (type == null)
						{
							continue;
						}
						string name = type.Name;
						if (name.EndsWith("WeatherDriver", StringComparison.OrdinalIgnoreCase))
						{
							driverType = type;
						}
						if (name.IndexOf("Weather", StringComparison.OrdinalIgnoreCase) >= 0
							&& name.IndexOf("Preset", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							presetManagerType = type;
						}
						if (found.Length < 512)
						{
							found.Append(' ').Append(type.FullName);
						}
					}
				}
				LogOnce("WeatherDriver по точному имени не найден;"
					+ " типы с 'Weather': " + (found.Length > 0 ? found.ToString() : "НЕТ"));
			}
			catch (Exception ex)
			{
				TE3Log.Write("ПОГОДА", "ОШИБКА поиска типа погоды: " + ex.Message);
			}
		}

		// Одноразовый отлад-лог с интервалом: до появления сцены попытки
		// идут каждые 30 секунд, и писать в лог чаще некуда.
		private static void LogOnce(string message)
		{
			if (timePropsLogged)
			{
				return;
			}
			timePropsLogged = true;
			nextTimePropDebug = Time.time + ResolveRetryS;
			TE3Log.Write("ПОГОДА", message);
		}

		// Дампит свойства и методы типа — нужен один раз, чтобы подобрать
		// правильное имя часа суток, если все известные имена неверны.
		private static void LogTimeProperties(Type type)
		{
			try
			{
				System.Text.StringBuilder sb = new System.Text.StringBuilder();
				sb.Append("ПОГОДА DEBUG ").Append(type.Name).Append(" float: ");
				int count = 0;
				foreach (PropertyInfo p in type.GetProperties(
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
				{
					if (p.PropertyType == typeof(float) || p.PropertyType == typeof(double))
					{
						if (count > 0) sb.Append(",");
						sb.Append(p.Name);
						count++;
					}
				}
				if (count == 0) sb.Append("НЕТ");
				sb.Append(" | методы->float: ");
				int mc = 0;
				foreach (MethodInfo m in type.GetMethods(
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
				{
					if (m.ReturnType == typeof(float) && m.GetParameters().Length == 0)
					{
						if (mc > 0) sb.Append(",");
						sb.Append(m.Name);
						mc++;
					}
				}
				if (mc == 0) sb.Append("НЕТ");
				TE3Log.Write("ПОГОДА", sb.ToString());
			}
			catch (Exception ex)
			{
				TE3Log.Write("ПОГОДА", "ОШИБКА дампа свойств: " + ex.Message);
			}
		}
	}
}
