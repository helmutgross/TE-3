using System;
using System.Collections.Generic;
using DV.WeatherSystem;
using UnityEngine;

namespace TE3Logic
{
	// Часы на щитке приборов скоростемера.
	//
	// Часы механические: их не гасит ни выключенная подсветка приборов, ни
	// Manometry_ON — заводятся они взводом (порт Clock.EXT_IN, 0..1) и
	// после идут сами. До взвода обе стрелки стоят в той позе, в которой
	// лежат в префабе; после взвода показывают общее время, установленное
	// по игровому.
	//
	// Пивоты обеих стрелок стоят в центре их оси поворота, поэтому
	// компенсировать точку петли не нужно (в отличие от жалюзи,
	// Te3Louvers): стрелка просто поворачивается, а позиция остаётся
	// базовой — как в старом M62_Clock_Behavior.
	//
	// Поворот: базовую позу снимаем с префаба (localEulerAngles и
	// localPosition на момент первого появления стрелки) и добавляем угол
	// в локальной Z. Обе стрелки в префабе имеют одинаковую ориентацию.
	//
	// Обе секции ТЭ-3 — отдельные вагоны со своими кабинами, компонент
	// навешивается на каждый, фильтра по PlayerManager.Car нет: часы должны
	// идти в обеих кабинах.
	public class Te3Clock : MonoBehaviour
	{
		private const string LogTag = "ЧАСЫ";

		// Порт взвода: 1 = часы заведены, 0 = стоят.
		private const string WoundPortId = "Clock.EXT_IN";
		private const float WoundThreshold = 0.95f;

		// Реальные имена мешей в кабине ТЭ-3 (подтверждены разведкой по
		// логу: .../CONTROLS/UPRAVLENIE/strelka_ch и strelka_min).
		// Matches() ищет по StartsWith, поэтому длинные имена вроде
		// strelka_chasovaya тоже покрываются этим паттерном.
		private static readonly string[] HourHandNames = { "strelka_ch" };
		private static readonly string[] MinuteHandNames = { "strelka_min" };

		// СЛ-2М: минутная делает оборот за час, часовая — за сутки.
		private const float MinuteDegPerMinute = 6f;
		private const float HourDegPerHour = 15f;

		// Поправка показания в градусах: если в префабе стрелки нарисованы
		// не строго «12:00», а с наклоном — довернуть здесь.
		private const float OffsetHour = 0f;
		private const float OffsetMinute = 0f;

		// Трансформ пишем только когда угол реально сдвинулся.
		private const float ApplyEpsilonDeg = 0.005f;

		private const float RetryIntervalS = 2f;
		private const float StatusIntervalS = 30f;

		private TrainCar car;
		private FastPort woundPort;
		private bool portFound;
		private bool portNotFoundLogged;
		private bool wound;
		public bool Wound => wound;

		private static TOD_Sky clockSky;
		private static float lastSkyHour = float.NaN;
		private static float clockHours = float.NaN;
		private static float hoursPerSecond;
		private static float clockSampleTime;
		private static int clockSampleFrame = -1;

		private readonly List<Hand> hourHands = new List<Hand>();
		private readonly List<Hand> minuteHands = new List<Hand>();
		private bool handsSearched;
		private float nextSearchTry;
		private float nextPortTry;
		private float nextStatus;
		private float lastHandDebugTime = -100f;
		private string lastReport;

		private float lastHourAngle;
		private float lastMinuteAngle;
		private bool hookedInterior;

		private class Hand
		{
			public Transform transform;
			public Vector3 baseEuler;
			public Vector3 baseLocalPos;
			// Последний записанный абсолютный угол Z. NaN = ещё не писали:
			// первая запись должна произойти при любом базовом угле.
			public float applied = float.NaN;
		}

		public static void Attach(TrainCar car)
		{
			if (car != null && car.GetComponent<Te3Clock>() == null)
			{
				car.gameObject.AddComponent<Te3Clock>();
			}
		}

		private void Awake()
		{
			car = GetComponent<TrainCar>();
		}

		private void Start()
		{
			if (car != null && !hookedInterior)
			{
				// Кабина грузится и выгружается на ходу: без подписки стрелки
				// найдутся один раз и останутся висеть мёртвыми ссылками.
				car.InteriorLoaded += OnInteriorLoaded;
				hookedInterior = true;
			}
			TE3Log.Write(LogTag, "часы скоростемера: взвод порт=" + WoundPortId
				+ " секция=" + Te3Sections.Name(car));
		}

		private void OnDestroy()
		{
			if (car != null && hookedInterior)
			{
				car.InteriorLoaded -= OnInteriorLoaded;
				hookedInterior = false;
			}
			hourHands.Clear();
			minuteHands.Clear();
		}

		private void OnInteriorLoaded(GameObject interior)
		{
			// Кабина перезагрузилась: старые стрелки уничтожены вместе со
			// старой кабиной, базовую позу надо снимать заново — иначе
			// новый меш повернулся бы от позы предыдущего.
			hourHands.Clear();
			minuteHands.Clear();
			handsSearched = false;
			lastReport = "";
			nextSearchTry = 0f;
		}

		private void LateUpdate()
		{
			if (car == null)
			{
				return;
			}
			if (Te3Net.IsAuthority && !wound)
				ReadWinding();

			// Интерьер выгружен (машинист вышел из кабины): стрелки мертвы
			// вместе с ним, читать нечего. Взведённость не сбрасываем —
			// механика помнит: часы заведены до конца сессии.
			if (car.loadedInterior == null)
			{
				DropHands();
				return;
			}

			if (!handsSearched && Time.time >= nextSearchTry)
			{
				nextSearchTry = Time.time + RetryIntervalS;
				FindHands();
			}
			if (!wound)
			{
				// Не заведены: стрелки стоят в префабной позе. Пишем каждый
				// кадр — сдвинуть их могла бы чужая анимация прибора.
				HoldBasePose();
				return;
			}

			if (Te3Net.IsAuthority)
				GetAuthorityTime(out _, out _);
			if (float.IsNaN(clockHours))
				return;

			float hours = CurrentHours();
			ApplyTime(hours);
			if (Time.time >= nextStatus)
			{
				nextStatus = Time.time + StatusIntervalS;
				LogStatus(hours);
			}
		}

		private void ReadWinding()
		{
			if (!portFound && Time.time >= nextPortTry)
			{
				nextPortTry = Time.time + RetryIntervalS;
				FindWoundPort();
			}
			if (portFound && woundPort != null && woundPort.Get() >= WoundThreshold)
				SetWound(true);
		}

		public void SetWound(bool value)
		{
			if (value && !wound)
				TE3Log.Write(LogTag, "взвод: часы запущены (" + WoundPortId + ") " + Te3Sections.Name(car));
			wound = value;
		}

		// ------------------------------------------------------------------
		// Стрелки
		// ------------------------------------------------------------------

		private static bool Matches(string name, string[] targets)
		{
			// Имя меша может приехать с хвостом " (Instance)" или
			// "_LOD1" — сравниваем ещё и по началу имени, как это делает
			// InstrumentBacklight для шкал.
			for (int i = 0; i < targets.Length; i++)
			{
				if (string.Equals(name, targets[i], StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
				if (name.StartsWith(targets[i], StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
			return false;
		}

		private static void Collect(List<Hand> list, Transform[] transforms,
			string[] names)
		{
			for (int i = 0; i < transforms.Length; i++)
			{
				Transform t = transforms[i];
				if (t == null || !Matches(t.name, names))
				{
					continue;
				}
				bool already = false;
				for (int j = 0; j < list.Count; j++)
				{
					if (list[j].transform == t)
					{
						already = true;
						break;
					}
				}
				if (already)
				{
					continue;
				}
				// Базовая поза снимается на первое появление стрелки: префаб
				// рисует её в нуле циферблата, и от этого нуля потом
				// накапливается угол.
				list.Add(new Hand
				{
					transform = t,
					baseEuler = CleanEuler(t.localEulerAngles),
					baseLocalPos = t.localPosition
				});
			}
		}

		private static Vector3 CleanEuler(Vector3 euler)
		{
			// Как GaugeUtils.CleanVector3 у М62: NaN/Inf в углах ломают
			// поворот совсем, поэтому подменяем на ноль.
			return new Vector3(
				SafeComponent(euler.x),
				SafeComponent(euler.y),
				SafeComponent(euler.z));
		}

		private static float SafeComponent(float value)
		{
			return float.IsNaN(value) || float.IsInfinity(value) ? 0f : value;
		}

		private void FindHands()
		{
			hourHands.RemoveAll(h => h.transform == null);
			minuteHands.RemoveAll(h => h.transform == null);

			Transform[] all = car.GetComponentsInChildren<Transform>(true);
			Collect(hourHands, all, HourHandNames);
			Collect(minuteHands, all, MinuteHandNames);
			// Стрелки живут в кабине, но вагон мог получить их и своим
			// деревом (у М62 часы искались в обоих местах сразу).
			if (car.loadedInterior != null)
			{
				Transform[] interior = car.loadedInterior
					.GetComponentsInChildren<Transform>(true);
				Collect(hourHands, interior, HourHandNames);
				Collect(minuteHands, interior, MinuteHandNames);
			}

			if (hourHands.Count > 0 && minuteHands.Count > 0)
			{
				handsSearched = true;
			}
			LogHands();
			// Если обе группы не найдены — выводим отладочный список всех
			// кандидатов (имена со strelk / час / мин), чтобы скорректировать
			// паттерны под реальный префаб кабины.
			if (!handsSearched && Time.time - lastHandDebugTime > 10f)
			{
				lastHandDebugTime = Time.time;
				LogHandCandidates(all);
				if (car.loadedInterior != null)
				{
					LogHandCandidates(car.loadedInterior
						.GetComponentsInChildren<Transform>(true));
				}
			}
		}

		private void LogHandCandidates(Transform[] transforms)
		{
			System.Text.StringBuilder sb = new System.Text.StringBuilder();
			sb.Append("ЧАСЫ DEBUG Kandidaten: ");
			int count = 0;
			for (int i = 0; i < transforms.Length; i++)
			{
				Transform t = transforms[i];
				if (t == null) continue;
				string name = t.name;
				if (name.IndexOf("strelk", System.StringComparison.OrdinalIgnoreCase) >= 0
					|| name.IndexOf("час", System.StringComparison.OrdinalIgnoreCase) >= 0
					|| name.IndexOf("мин", System.StringComparison.OrdinalIgnoreCase) >= 0
					|| name.IndexOf("стрелк", System.StringComparison.OrdinalIgnoreCase) >= 0)
				{
					if (count > 0) sb.Append(", ");
					sb.Append(name);
					sb.Append("@");
					sb.Append(Path(t));
					count++;
				}
			}
			if (count > 0)
			{
				TE3Log.Write(LogTag, sb.ToString());
			}
			else
			{
				TE3Log.Write(LogTag, "ЧАСЫ DEBUG: кандидатов на стрелки не найдено (strelk/час/мин)");
			}
		}

		private void LogHands()
		{
			// Отчёт только при изменении: до появления кабины попытки идут
			// каждые две секунды, и писать в лог нечего.
			string report = "стрелки: часовая=" + ReportHands(hourHands)
				+ " минутная=" + ReportHands(minuteHands);
			if (string.Equals(report, lastReport, StringComparison.Ordinal))
			{
				return;
			}
			lastReport = report;
			TE3Log.Write(LogTag, report);
		}

		private static string ReportHands(List<Hand> list)
		{
			if (list.Count == 0)
			{
				return "НЕ НАЙДЕНА";
			}
			System.Text.StringBuilder sb = new System.Text.StringBuilder();
			for (int i = 0; i < list.Count; i++)
			{
				Transform t = list[i].transform;
				if (t == null)
				{
					continue;
				}
				if (sb.Length > 0)
				{
					sb.Append(',');
				}
				sb.Append(t.name).Append("@").Append(Path(list[i].transform));
			}
			return sb.ToString();
		}

		private static string Path(Transform t)
		{
			string path = t.name;
			int guard = 0;
			Transform cur = t.parent;
			while (cur != null && guard < 8)
			{
				path = cur.name + "/" + path;
				cur = cur.parent;
				guard++;
			}
			return path;
		}

		private void DropHands()
		{
			if (hourHands.Count == 0 && minuteHands.Count == 0)
			{
				return;
			}
			// Интерьер выгружен: ссылки на его меши протухли, поиск
			// повторится при следующем появлении кабины.
			hourHands.Clear();
			minuteHands.Clear();
			handsSearched = false;
			lastReport = "";
		}

		private void HoldBasePose()
		{
			for (int i = 0; i < hourHands.Count; i++)
			{
				ApplyBasePose(hourHands[i]);
			}
			for (int i = 0; i < minuteHands.Count; i++)
			{
				ApplyBasePose(minuteHands[i]);
			}
		}

		private static void ApplyBasePose(Hand hand)
		{
			if (hand.transform == null)
			{
				return;
			}
			hand.transform.localEulerAngles = hand.baseEuler;
			hand.transform.localPosition = hand.baseLocalPos;
			hand.applied = hand.baseEuler.z;
		}

		// ------------------------------------------------------------------
		// Время
		// ------------------------------------------------------------------

		internal static void ResetTime()
		{
			clockSky = null;
			lastSkyHour = float.NaN;
			clockHours = float.NaN;
			hoursPerSecond = 0f;
			clockSampleFrame = -1;
		}

		public static void GetAuthorityTime(out float hours, out float rate)
		{
			int frame = Time.frameCount;
			if (frame != clockSampleFrame)
			{
				clockSampleFrame = frame;
				var sky = TOD_Sky.Instance;
				if (sky != clockSky)
				{
					clockSky = sky;
					lastSkyHour = float.NaN;
				}
				float current = CurrentHours();
				if (TryGetGameClockHours(out float worldHour) && worldHour != lastSkyHour)
				{
					lastSkyHour = worldHour;
					current = worldHour;
				}
				var skyTime = sky != null && sky.Initialized ? sky.Components.Time : null;
				bool worldClockRuns = skyTime != null && sky.Cycle != null && skyTime.ProgressTime
					&& !sky.Cycle.Hour.IsOverridden;
				float dayLength = skyTime == null ? 30f : worldClockRuns
					? (float)skyTime.DayLengthInMinutes : skyTime.DayLengthInMinutes.RealValue;
				if (!(dayLength > 0f) || float.IsInfinity(dayLength))
					dayLength = 30f;
				float newRate = 24f / (60f * dayLength);
				if (worldClockRuns && skyTime.UseTimeCurve)
				{
					float adjustedRate = skyTime.ApplyTimeCurve(newRate);
					if (adjustedRate > 0f && !float.IsInfinity(adjustedRate))
						newRate = adjustedRate;
				}
				// При фиксированном времени не двигается небо. Механические
				// часы продолжают ход от последней установки времени.
				SetClockTime(current, newRate);
			}
			hours = CurrentHours();
			rate = hoursPerSecond;
		}

		private static bool TryGetGameClockHours(out float hours)
		{
			var weather = WeatherDriver.Instance;
			if (weather != null && weather.manager != null && clockSky != null && clockSky.Initialized)
			{
				// тот же DateTime, что читает штатный WorldClockController
				hours = (float)weather.manager.DateTime.TimeOfDay.TotalHours;
				return true;
			}
			return Te3WeatherTime.TryHours(out hours);
		}

		public static void ApplyAuthorityTime(float hours, float rate)
		{
			if (!(hours >= 0f && hours < 24f && rate >= 0f) || float.IsInfinity(rate))
				return;

			float current = CurrentHours();
			float error = Mathf.Repeat(hours - current + 12f, 24f) - 12f;
			// Small offsets from packet delivery are corrected by changing the clock rate.
			// Larger changes are applied immediately, including across midnight.
			if (float.IsNaN(current) || rate == 0f || Mathf.Abs(error) > 2f * rate)
			{
				SetClockTime(hours, rate);
				return;
			}
			float correction = Mathf.Clamp(error / 2f, -0.25f * rate, 0.25f * rate);
			SetClockTime(current, rate + correction);
		}

		private static void SetClockTime(float hours, float rate)
		{
			clockHours = hours;
			hoursPerSecond = rate;
			clockSampleTime = Time.time;
		}

		private static float CurrentHours()
		{
			return Mathf.Repeat(clockHours + (Time.time - clockSampleTime) * hoursPerSecond, 24f);
		}

		private void ApplyTime(float hours)
		{
			lastMinuteAngle = OffsetMinute
				+ (hours % 1f) * 60f * MinuteDegPerMinute;
			lastHourAngle = OffsetHour + (hours % 24f) * HourDegPerHour;
			SetAngle(hourHands, lastHourAngle);
			SetAngle(minuteHands, lastMinuteAngle);
		}

		private static void SetAngle(List<Hand> list, float angle)
		{
			for (int i = 0; i < list.Count; i++)
			{
				Hand hand = list[i];
				if (hand.transform == null)
				{
					continue;
				}
				float z = hand.baseEuler.z + angle;
				// applied=NaN (стрелка только что найдена) — сравнение с NaN
				// даст false, поэтому NaN проверяем явно: первая запись
				// обязана произойти.
				if (!float.IsNaN(hand.applied)
					&& Mathf.Abs(z - hand.applied) <= ApplyEpsilonDeg)
				{
					continue;
				}
				hand.applied = z;
				hand.transform.localEulerAngles = new Vector3(
					hand.baseEuler.x, hand.baseEuler.y, z);
				// Пивот в центре оси: позиция от поворота не уходит, но на
				// всякий случай держим базовую — её мог бы сдвинуть чужой
				// скрипт прибора.
				hand.transform.localPosition = hand.baseLocalPos;
			}
		}

		private void LogStatus(float hours)
		{
			TE3Log.Write(LogTag, "время " + FormatTime(hours)
				+ " часовая=" + lastHourAngle.ToString("F1") + "°"
				+ " минутная=" + lastMinuteAngle.ToString("F1") + "°"
				+ " стрелок=" + hourHands.Count + "/" + minuteHands.Count);
		}

		private static string FormatTime(float hours)
		{
			float h = Mathf.Repeat(hours, 24f);
			int hh = (int)h;
			int mm = (int)((h - (float)hh) * 60f);
			return hh.ToString("00") + ":" + mm.ToString("00");
		}

		// ------------------------------------------------------------------
		// Порт взвода
		// ------------------------------------------------------------------

		private void FindWoundPort()
		{
			FastPort found;
			if (SimPortReader.TryGet(car, WoundPortId, out found) && found != null)
			{
				woundPort = found;
				portFound = true;
				TE3Log.Write(LogTag, "порт " + WoundPortId + " подключён, жду взвод");
				return;
			}
			if (!portNotFoundLogged)
			{
				portNotFoundLogged = true;
				TE3Log.Write(LogTag, "порт " + WoundPortId
					+ " пока не найден — часы стоят до его появления");
			}
		}
	}
}
