using System;
using System.Collections.Generic;
using System.Reflection;
using DV.PointSet;
using DV.Signs;
using UnityEngine;

namespace TE3Logic
{
	// Путевые события (знаки ограничения скорости вдоль пути). Порт из
	// старого мода М62: события строятся один раз на путь рейкастом по
	// коллайдерам знаков и затем переиспользуются.
	public abstract class TrackEvent
	{
		protected TrackEvent(double span)
		{
			this.span = span;
		}

		public abstract TrackEvent WithSpan(double span);

		public readonly double span;
	}

	public class SpeedLimitEvent : TrackEvent
	{
		public SpeedLimitEvent(double span, bool direction, int limit) : base(span)
		{
			this.direction = direction;
			this.limit = limit;
		}

		public override TrackEvent WithSpan(double span)
		{
			return new SpeedLimitEvent(span, direction, limit);
		}

		public readonly bool direction;
		public readonly int limit;
	}

	public class DualSpeedLimitEvent : SpeedLimitEvent
	{
		public DualSpeedLimitEvent(double span, bool direction, int limit, int rightLimit)
			: base(span, direction, limit)
		{
			this.rightLimit = rightLimit;
		}

		public override TrackEvent WithSpan(double span)
		{
			return new DualSpeedLimitEvent(span, direction, limit, rightLimit);
		}

		public readonly int rightLimit;
	}

	public class JunctionEvent : TrackEvent
	{
		public JunctionEvent(double span, Junction junction) : base(span)
		{
			this.junction = junction;
		}

		public override TrackEvent WithSpan(double span)
		{
			return new JunctionEvent(span, junction);
		}

		public readonly Junction junction;
	}

	// Индекс событий на пути. Рейкаст вдоль рейка находит коллайдеры
	// знаков и разбирает их текстовое имя в ограничения скорости.
	public static class TrackIndexer
	{
		private const int HUD_LAYER = 30;

		private static readonly Dictionary<RailTrack, List<TrackEvent>> indexedTracks =
			new Dictionary<RailTrack, List<TrackEvent>>();

		private static readonly FieldInfo psField =
			typeof(RailTrack).GetField("pointSet", BindingFlags.Instance | BindingFlags.NonPublic);

		private static readonly RaycastHit[] raycastHits = new RaycastHit[128];

		private static readonly char[] newlineSeparators = new char[] { '\n' };

		public static void Clear()
		{
			indexedTracks.Clear();
		}

		// Чистим только сгнившие ключи (уничтоженные RailTrack), не снося
		// кэш целиком при стриминге мира.
		// Вызывается из AlsnBridge при смене мира и фоном: пока активен DVSignals,
		// знаковый путь не идёт ‘ и мёртвые ключи без чистки.
		public static void PurgeStale()
		{
			if (indexedTracks.Count == 0)
			{
				return;
			}
			List<RailTrack> dead = null;
			foreach (RailTrack track in indexedTracks.Keys)
			{
				if (track == null)
				{
					if (dead == null)
					{
						dead = new List<RailTrack>();
					}
					dead.Add(track);
				}
			}
			if (dead != null)
			{
				for (int i = 0; i < dead.Count; i++)
				{
					indexedTracks.Remove(dead[i]);
				}
			}
		}

		public static List<TrackEvent> GetTrackEvents(RailTrack track)
		{
			if (track == null)
			{
				return new List<TrackEvent>();
			}
			if (!indexedTracks.TryGetValue(track, out List<TrackEvent> list))
			{
				list = GenerateTrackEvents(track);
				indexedTracks[track] = list;
			}
			return list;
		}

		private static List<TrackEvent> GenerateTrackEvents(RailTrack track)
		{
			List<TrackEvent> list = new List<TrackEvent>();
			EquiPointSet pointSet = (psField != null ? psField.GetValue(track) : null) as EquiPointSet;
			if (pointSet == null)
			{
				return list;
			}
			EquiPointSet resampled = EquiPointSet.ResampleEquidistant(
				pointSet, Mathf.Min(10f, (float)pointSet.span / 3f), 0f, false, true);
			Vector3 move = WorldMover.currentMove;
			foreach (EquiPointSet.Point point in resampled.points)
			{
				int count = Physics.RaycastNonAlloc(
					new Ray((Vector3)point.position + move, point.forward),
					raycastHits, (float)point.spanToNextPoint, 1073741824);
				for (int i = 0; i < count; i++)
				{
					RaycastHit hit = raycastHits[i];
					ParseSign(hit.collider.name,
						Vector3.Dot(hit.collider.transform.forward, point.forward) < 0f,
						point.span + (double)hit.distance, list);
				}
			}
			return list;
		}

		private static void ParseSign(string text, bool direction, double span, List<TrackEvent> events)
		{
			if (string.IsNullOrEmpty(text) || events == null)
			{
				return;
			}
			string[] parts = text.Split(newlineSeparators, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 0)
			{
				return;
			}
			if (!int.TryParse(parts[0].Trim(), out int speed))
			{
				return;
			}
			int limit = speed >= 20 ? speed : speed * 10;
			int rightLimit = 0;
			if (parts.Length > 1 && int.TryParse(parts[1].Trim(), out rightLimit))
			{
				events.Add(new DualSpeedLimitEvent(span, direction, limit, rightLimit >= 20 ? rightLimit : rightLimit * 10));
			}
			else
			{
				events.Add(new SpeedLimitEvent(span, direction, limit));
			}
		}

		// Готовим коллайдер знака для рейкаста: имя коллайдера = текст
		// знака, слой 30, вытянутая капсула поперёк пути.
		public static void SetupSign(SignDebug sd)
		{
			if (sd == null)
			{
				return;
			}
			CapsuleCollider capsule = sd.gameObject.GetComponent<CapsuleCollider>();
			if (capsule != null && capsule.center.x > 1.5f && sd.gameObject.layer == HUD_LAYER)
			{
				return;
			}
			sd.gameObject.layer = HUD_LAYER;
			if (capsule == null)
			{
				capsule = sd.gameObject.AddComponent<CapsuleCollider>();
			}
			capsule.name = sd.text;
			capsule.isTrigger = true;
			capsule.radius = 1.2f;
			capsule.height = 10f;
			capsule.center = new Vector3(2f, 0f, 0f);
		}
	}

	// Идёт по пути вперёд и собирает знаки/развилки. Порт из М62.
	public static class TrackFollower
	{
		private static readonly FieldInfo psField =
			typeof(RailTrack).GetField("pointSet", BindingFlags.Instance | BindingFlags.NonPublic);

		private static readonly Collider[] overlapColliders = new Collider[128];

		private const float ObstacleSearchStepM = 10f;
		private const float NearSearchStepM = 2f;
		private const float NearObstacleM = 30f;

		public static void GetSpeedLimits(TrainCar car, out float current, out float next, out float dist)
		{
			current = next = dist = 0f;
			if (car == null || car.Bogies.Length == 0)
			{
				return;
			}
			bool forward = ForwardSpeedMs(car) >= -0.1f;
			Bogie bogie = forward ? car.Bogies[0] : car.Bogies[car.Bogies.Length - 1];
			if (bogie.track == null)
			{
				return;
			}
			bool alongPositive = bogie.TrackDirectionSign > 0f == forward;
			foreach (TrackEvent ev in ResolveJunctionSpeedLimits(
				FollowTrack(bogie.track, bogie.traveller.Span, alongPositive ? -5000.0 : 5000.0)))
			{
				if (ev is SpeedLimitEvent sl && sl.direction == alongPositive)
				{
					current = sl.limit;
					break;
				}
			}
			foreach (TrackEvent ev in ResolveJunctionSpeedLimits(
				FollowTrack(bogie.track, bogie.traveller.Span, alongPositive ? 3500.0 : -3500.0)))
			{
				if (ev is SpeedLimitEvent sl && sl.direction == alongPositive && ev.span > 1.0)
				{
					next = sl.limit;
					dist = (float)ev.span;
					break;
				}
			}
		}

		private static IEnumerable<TrackEvent> FollowTrack(RailTrack track, double startSpan, double distance)
		{
			double distanceFromStart = 0.0;
			bool travelDir = distance > 0.0;
			double absDist = Math.Abs(distance);
			for (int i = 0; i < 150; i++)
			{
				List<TrackEvent> events = TrackIndexer.GetTrackEvents(track);
				if (!travelDir)
				{
					for (int e = events.Count - 1; e >= 0; e--)
					{
						TrackEvent ev = events[e];
						double rel = startSpan - ev.span;
						if (rel >= 0.0)
						{
							double total = rel + distanceFromStart;
							if (total > absDist)
							{
								yield break;
							}
							yield return ev.WithSpan(total);
						}
					}
				}
				else
				{
					for (int j = 0; j < events.Count; j++)
					{
						TrackEvent ev = events[j];
						double rel = ev.span - startSpan;
						if (rel >= 0.0)
						{
							double total = rel + distanceFromStart;
							if (total > absDist)
							{
								yield break;
							}
							yield return ev.WithSpan(total);
						}
					}
				}
				Junction nbJunction = travelDir ? track.outJunction : track.inJunction;
				Junction.Branch nb = travelDir ? track.GetOutBranch() : track.GetInBranch();
				EquiPointSet pointSet = psField.GetValue(track) as EquiPointSet;
				double trackLength = pointSet != null ? pointSet.span : 0.0;
				distanceFromStart += travelDir ? (trackLength - startSpan) : startSpan;
				if (nb == null || nb.track == null)
				{
					break;
				}
				if (nbJunction != null)
				{
					yield return new JunctionEvent(distanceFromStart, nbJunction);
				}
				track = nb.track;
				double newSpan;
				if (!nb.first)
				{
					EquiPointSet nextPointSet = psField.GetValue(track) as EquiPointSet;
					newSpan = nextPointSet != null ? nextPointSet.span : 0.0;
				}
				else
				{
					newSpan = 0.0;
				}
				startSpan = newSpan;
				if (distanceFromStart > absDist)
				{
					break;
				}
			}
		}

		private static IEnumerable<TrackEvent> ResolveJunctionSpeedLimits(IEnumerable<TrackEvent> events)
		{
			List<TrackEvent> eventList = new List<TrackEvent>(events);
			for (int i = 0; i < eventList.Count; i++)
			{
				TrackEvent ev = eventList[i];
				if (ev is DualSpeedLimitEvent dual)
				{
					JunctionEvent nextJunction = null;
					for (int j = i + 1; j < eventList.Count; j++)
					{
						if (eventList[j] is JunctionEvent je)
						{
							nextJunction = je;
							break;
						}
					}
					bool useLeft = nextJunction == null || nextJunction.junction.selectedBranch <= 0;
					yield return new SpeedLimitEvent(dual.span, dual.direction,
						useLeft ? dual.limit : dual.rightLimit);
				}
				else
				{
					yield return eventList[i];
				}
			}
		}

	// Дистанция до ближайшего другого поезда (вагона не из нашего
	// состава) впереди. -1, если не найден.
	// Продольная скорость без деления на масштаб: GetForwardSpeed()
	// на префабах ТЭ-3 даёт ≈0 из-за неединичного масштаба.
	private static float ForwardSpeedMs(TrainCar car)
	{
		if (car == null || car.rb == null || car.transform == null)
		{
			return 0f;
		}
		float ms = Vector3.Dot(car.rb.velocity, car.transform.forward);
		return float.IsNaN(ms) || float.IsInfinity(ms) ? 0f : ms;
	}

	public static float GetObstacleDistance(TrainCar loco, float maxSearchDist)
	{
		if (loco == null || loco.trainset == null || loco.trainset.cars.Count == 0)
		{
			return -1f;
		}
		bool forward = ForwardSpeedMs(loco) >= -0.1f;
		TrainCar car = forward ? loco.trainset.cars[0] : loco.trainset.cars[loco.trainset.cars.Count - 1];
		Bogie bogie = forward ? car.Bogies[0] : car.Bogies[car.Bogies.Length - 1];
		if (bogie.track == null)
		{
			return -1f;
		}
		bool alongPositive = bogie.TrackDirectionSign > 0f == forward;
		return GetObstacleDistanceFrom(bogie.track, bogie.traveller.Span,
			alongPositive, loco.trainset, maxSearchDist);
	}

	// Тот же поиск, но старт и направление заданы явно. Нужен провайдеру
	// сигналов: препятствие обязано считаться от той же тележки и в ту же
	// сторону, что и сигнал, иначе задняя секция смотрит назад и ловит
	// вагоны за кормой (ложный красный при зелёных впереди).
	public static float GetObstacleDistanceFrom(RailTrack startTrack, double startSpan,
		bool alongPositive, object excludeTrainset, float maxSearchDist)
	{
		if (startTrack == null || excludeTrainset == null || maxSearchDist <= 0f)
		{
			return -1f;
		}
			RailTrack track = startTrack;
		double span = startSpan;
		float travelled = 0f;
			Vector3 move = WorldMover.currentMove;
			PointSetTraveller traveller = null;
			RailTrack travellerTrack = null;
			for (int i = 0; i < 60; i++)
			{
				EquiPointSet pointSet = psField.GetValue(track) as EquiPointSet;
				if (pointSet == null)
				{
					break;
				}
				if (traveller == null || travellerTrack != track)
				{
					traveller = new PointSetTraveller(pointSet, false);
					travellerTrack = track;
				}
				double trackLength = pointSet.span;
				while (travelled < maxSearchDist)
				{
					// Ближняя зона пытаемся мельче: при шаге 10 м
					// вагон на 5–7 м впереди вообще не виден.
					float step = travelled < NearObstacleM ? NearSearchStepM : ObstacleSearchStepM;
					span += alongPositive ? step : -step;
					travelled += step;
					if (alongPositive ? span > trackLength : span < 0.0)
					{
						break;
					}
					traveller.MoveToSpan(span);
					int count = Physics.OverlapSphereNonAlloc(
						(Vector3)traveller.worldPosition + move, 2.5f, overlapColliders, 1024);
				for (int j = 0; j < count; j++)
				{
					TrainCar other = overlapColliders[j].GetComponentInParent<TrainCar>();
					if (other != null && other.trainset != null
						&& !ReferenceEquals(other.trainset, excludeTrainset))
					{
						return travelled;
					}
				}
				}
				if (travelled >= maxSearchDist)
				{
					break;
				}
				Junction.Branch branch = alongPositive ? track.GetOutBranch() : track.GetInBranch();
				if (branch == null || branch.track == null)
				{
					// Конец пути (тупик, край стримленной зоны) — ЭТО
					// НЕ препятствие. Раньше возвращалось пройденное
					// расстояние, и проверка obstacle > 0 && < 400 считала
					// тупик препятствием — в кабине вечный ЖК. Возвращаем
					// -1 (нет препятствия), как и при превышении дистанции поиска.
					return -1f;
				}
				track = branch.track;
				if (!branch.first)
				{
					EquiPointSet nextPointSet = psField.GetValue(track) as EquiPointSet;
					span = nextPointSet != null ? nextPointSet.span : 0.0;
				}
				else
				{
					span = 0.0;
				}
				alongPositive = branch.first;
			}
			return -1f;
		}
	}

	// Запасной источник показания АЛСН, когда сигнального мода нет:
	// по знакам ограничения скорости впереди.
	public static class SignBasedAlsnProvider
	{
		private static float lastPurge;

		// Дальность видимости знака для знакового режима, м.
		private const float SignVisibleM = 1000f;

		public static bool TryGetLampState(TrainCar car, out AlsnTrackState state)
		{
			state = default(AlsnTrackState);
			if (car == null)
			{
				return false;
			}
			if (Time.realtimeSinceStartup - lastPurge > 5f)
			{
				lastPurge = Time.realtimeSinceStartup;
				TrackIndexer.PurgeStale();
			}
			TrackFollower.GetSpeedLimits(car, out float current, out float next, out float dist);
			int lampCode = AlsnLampCode.Green;
			// Один порог для всего знакового режима: раньше было
			// 1200 для белого и 1000 для разницы — знак на 1001–1199 м
			// давал зелёный вместо белого.
			if (next <= 0f || dist > SignVisibleM)
			{
				lampCode = AlsnLampCode.White;
			}
			else if (dist <= SignVisibleM && next < current)
			{
				lampCode = next <= 30f ? AlsnLampCode.YellowRed : AlsnLampCode.Yellow;
			}
			state = new AlsnTrackState(lampCode, current, next, dist, false);
			return true;
		}
	}
}
