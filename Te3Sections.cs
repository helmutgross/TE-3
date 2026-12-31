using System;
using System.Collections.Generic;
using System.Text;
using DV.MultipleUnit;
using UnityEngine;

namespace TE3Logic
{
	// Секции ТЭ-3.
	//
	// Настоящий ТЭ-3 двухсекционный: две секции, связанные
	// MU-кабелем. Публичен, чтобы сетевой слой мог обходить все секции.
	public static class Te3Sections
	{
		// Все ТЭ-3, на которые мод навесил компоненты. Нужен, чтобы дать
		// имя второй секции в логе и найти партнёра без обхода всей сцены.
		private static readonly List<TrainCar> Cars = new List<TrainCar>();

		// Поведение по вагону. UpdateSmeRole/PneumaticMaster/CountCutsOpen
		// и сумма мощности каждый физтик/кадр дёргали GetComponent на
		// каждый вагон состава — нативный вызов, в разы дороже поиска в
		// словаре. Ссылку кэшируем; протухшие (уничтоженные) записи
		// чистятся по времени, вагон без компонента кэшируем тоже —
		// повторный GetComponent по нему не идёт до чистки.
		private static readonly Dictionary<TrainCar, TE3_395_Behavior> behaviors =
			new Dictionary<TrainCar, TE3_395_Behavior>();
		private static float lastBehaviorPrune = -100f;

		public static TE3_395_Behavior Behavior(TrainCar car)
		{
			if (car == null)
			{
				return null;
			}
			if (Time.realtimeSinceStartup - lastBehaviorPrune >= 5f)
			{
				lastBehaviorPrune = Time.realtimeSinceStartup;
				PruneBehaviors();
			}
			TE3_395_Behavior behavior;
			// Проверка на null — через оператор Unity: уничтоженный
			// компонент даёт true, и тогда идём за свежим.
			if (behaviors.TryGetValue(car, out behavior) && behavior != null)
			{
				return behavior;
			}
			behavior = car.GetComponent<TE3_395_Behavior>();
			behaviors[car] = behavior;
			return behavior;
		}

		// Все зарегистрированные секции ТЭ-3 (для проверки неисправностей
		// на обеих секциях сразу). Возвращает копию списка, чтобы вызывающий
		// код не мог модифицировать оригинал.
		public static List<TrainCar> AllCars()
		{
			lock (Cars)
			{
				return new List<TrainCar>(Cars);
			}
		}

		// Индекс секции в MU-группе (0-based). Нужно для подписи неисправностей
		// «Секция 1», «Секция 2» и т.д.
		public static int GetSectionIndex(TrainCar car)
		{
			if (car == null) return -1;
			Prune();
			for (int i = 0; i < Cars.Count; i++)
				if (Cars[i] == car) return i;
			return -1;
		}

		// Имя секции для отображения в UI: «Секция 1», «Секция 2».
		public static string GetSectionName(TrainCar car)
		{
			var idx = GetSectionIndex(car);
			return idx >= 0 ? "Секция " + (idx + 1) : "Секция ?";
		}

		private static void PruneBehaviors()
		{
			List<TrainCar> dead = null;
			foreach (TrainCar key in behaviors.Keys)
			{
				if (key == null)
				{
					if (dead == null)
					{
						dead = new List<TrainCar>();
					}
					dead.Add(key);
					continue;
				}
				if (behaviors[key] == null)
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
					behaviors.Remove(dead[i]);
				}
			}
		}

		private static bool muHooked;

		// Сколько вагонов обходим по MU-цепочке. Больше двух-трёх секций
		// в мод не закладываем, но ограничение обязательно: цепочка
		// в теории может зациклиться.
		private const int MaxWalk = 8;

		// ------------------------------------------------------------------
		// Регистрация
		// ------------------------------------------------------------------

		public static void Register(TrainCar car)
		{
			if (car == null)
			{
				return;
			}
			Prune();
			if (!Cars.Contains(car))
			{
				Cars.Add(car);
			}
			HookMu();
		}

		public static void Shutdown()
		{
			FieldSteps.Shutdown();

			if (muHooked)
			{
				MultipleUnitCable.AnyConnectionChanged -= OnMuConnectionChanged;
				muHooked = false;
			}
			Cars.Clear();
			behaviors.Clear();
			Te3LocomotivePairs.Reset();
		}

		// Уничтоженные вагоны убираем лениво: отдельного события об
		// уничтожении TrainCar в моде нет, а список растёт только при спавне.
		private static void Prune()
		{
			for (int i = Cars.Count - 1; i >= 0; i--)
			{
				// Сравнение через оператор Unity: уничтоженный MonoBehaviour
				// даёт true на == null, хотя ссылка в списке ещё жива.
				if (Cars[i] == null)
				{
					Cars.RemoveAt(i);
				}
			}
		}

		public static int RegisteredCount
		{
			get
			{
				Prune();
				return Cars.Count;
			}
		}

		// Обход всех живых ТЭ-3, которым мод уже навесил компоненты. Нужен
		// сетевому слою: согласовать наличие съёмных рукояток с режимом,
		// который прислал хост.
		public static void ForEachCar(Action<TrainCar> action)
		{
			if (action == null)
			{
				return;
			}
			Prune();
			for (int i = 0; i < Cars.Count; i++)
			{
				if (Cars[i] != null)
				{
					action(Cars[i]);
				}
			}
		}

		// ------------------------------------------------------------------
		// Состояние MU
		// ------------------------------------------------------------------

		public static bool IsTe3(TrainCar car)
		{
			return car != null && TE3PatchCache.IsTE3Name(car.gameObject.name);
		}

		// На вагоне есть модуль Multiple-Unit. У ТЭ-3 он есть всегда,
		// так что это проверка «мод вообще работает с ТЭ-3».
		public static bool HasMultipleUnit(TrainCar car)
		{
			return car != null && car.IsMultipleUnit && car.muModule != null;
		}

		// MU-кабели соединены — значит вагон работает как часть одного
		// тепловоза, и секцию можно искать.
		public static bool MuEngaged(TrainCar car)
		{
			return HasMultipleUnit(car)
				&& (car.muModule.ConnectedFront || car.muModule.ConnectedRear);
		}

		// ------------------------------------------------------------------
		// Состав секций
		// ------------------------------------------------------------------

		// Все ТЭ-3 в одной MU-группе, от головы к хвосту. Идём по кабелям
		// в обе стороны; не-ТЭ-3 (например, М62 в том же MU) пропускаем,
		// но обход не прекращаем — секция может быть дальше по цепочке.
		public static List<TrainCar> Group(TrainCar car)
		{
			List<TrainCar> result = new List<TrainCar>();
			if (car == null)
			{
				return result;
			}
			if (IsTe3(car))
			{
				result.Add(car);
			}
			TrainCar back = Neighbour(car, false);
			int guard = 0;
			while (back != null && guard++ < MaxWalk && !result.Contains(back))
			{
				if (IsTe3(back))
				{
					result.Insert(0, back);
				}
				back = Neighbour(back, false);
			}
			TrainCar forward = Neighbour(car, true);
			guard = 0;
			while (forward != null && guard++ < MaxWalk && !result.Contains(forward))
			{
				if (IsTe3(forward))
				{
					result.Add(forward);
				}
				forward = Neighbour(forward, true);
			}
			return result;
		}

		// Соседняя секция по MU, то есть вторая секция тепловоза. Для
		// односекционного тепловоза и для расцепленного — null.
		public static TrainCar Partner(TrainCar car)
		{
			if (car == null)
			{
				return null;
			}
			List<TrainCar> group = Group(car);
			for (int i = 0; i < group.Count; i++)
			{
				if (group[i] != car)
				{
					return group[i];
				}
			}
			return null;
		}

		public static int SectionCount(TrainCar car)
		{
			return car == null ? 0 : Group(car).Count;
		}

		// Головная секция — та, у которой ничего нет впереди.
		public static bool IsLeadingSection(TrainCar car)
		{
			if (car == null)
			{
				return false;
			}
			List<TrainCar> group = Group(car);
			return group.Count > 0 && group[0] == car;
		}

		// Секция смотрит назад (хвостовая в MU-группе): есть MU-сосед сзади,
		// значит задняя часть этой секции соединена с другой секцией, и
		// физически она обращена в направлении от головы поезда.
		// В MU-составе из двух секций, стоящих лицом к лицу, хвостовая
		// секция смотрит назад — её реверсор при копировании с ведущей
		// должен инвертироваться (0.5→0.5, 1.0→0.0, 0.0→1.0).
		public static bool IsFacingBackward(TrainCar car)
		{
			if (car == null || !HasMultipleUnit(car))
			{
				return false;
			}
			MultipleUnitModule module = car.muModule;
			MultipleUnitCable rearCable = module.RearCable;
			// Если есть MU-сосед сзади — секция хвостовая, смотрит назад.
			return rearCable != null && rearCable.IsConnected && rearCable.connectedTo != null;
		}

		// Сосед по MU-кабелю в указанную сторону. Без проверки на ТЭ-3:
		// обход должен уметь пройти сквозь чужой вагон.
		private static TrainCar Neighbour(TrainCar car, bool forward)
		{
			if (!HasMultipleUnit(car))
			{
				return null;
			}
			MultipleUnitModule module = car.muModule;
			MultipleUnitCable cable = forward ? module.FrontCable : module.RearCable;
			if (cable == null || !cable.IsConnected || cable.connectedTo == null)
			{
				return null;
			}
			MultipleUnitModule other = cable.connectedTo.muModule;
			if (other == null || other.train == null)
			{
				return null;
			}
			return other.train;
		}

		public static void TryRegisterConnectedPair(TrainCar car)
		{
			if (!Te3Net.IsAuthority || !IsTe3(car) || Te3LocomotivePairs.TryGetPair(car, out _, out _))
				return;
			var front = Neighbour(car, true);
			var rear = Neighbour(car, false);
			if (IsTe3(front) == IsTe3(rear))
				return;

			var partner = IsTe3(front) ? front : rear;
			if (car.frontCoupler?.coupledTo?.train != partner && car.rearCoupler?.coupledTo?.train != partner)
				return;
			var partnerFront = Neighbour(partner, true);
			var partnerRear = Neighbour(partner, false);
			if ((partnerFront == car && !IsTe3(partnerRear))
				|| (partnerRear == car && !IsTe3(partnerFront)))
				Te3LocomotivePairs.Register(car, partner);
		}

		// ------------------------------------------------------------------
		// Фолбэк: сцепка без MU
		//
		// Если вагоны сцеплены автосцепкой, но MU-кабель не соединён, секций
		// для нас по-прежнему одна. Обычно это значит, что нет лицензии
		// Multiple-Unit: ConnectCablesOfConnectedCouplersIfMultipleUnitSupported
		// молча ничего не делает, если её не куплено. Такой случай надо
		// называть прямо, иначе игрок гадает, почему вторая секция молчит.
		// ------------------------------------------------------------------

		// Физически сцепленный сосед — любой вагон, ТЭ-3 или нет.
		public static TrainCar CoupledNeighbour(TrainCar car)
		{
			if (car == null || car.couplers == null)
			{
				return null;
			}
			for (int i = 0; i < car.couplers.Length; i++)
			{
				Coupler coupler = car.couplers[i];
				if (coupler == null || coupler.coupledTo == null)
				{
					continue;
				}
				TrainCar other = coupler.coupledTo.train;
				if (other != null && other != car)
				{
					return other;
				}
			}
			return null;
		}

		// Физически сцепленный сосед-ТЭ-3. Не зависит от лицензии MU.
		public static TrainCar CoupledTe3Neighbour(TrainCar car)
		{
			TrainCar other = CoupledNeighbour(car);
			return IsTe3(other) ? other : null;
		}

		// ------------------------------------------------------------------
		// Лог
		// ------------------------------------------------------------------

		// Мультисекционный ТЭ-3 = 2 секции: головная и вторая, соединённые
		// MU-кабелем. Если сцепка есть, а MU — нет, мод честно пишет, что
		// секция одна и почему.
		public static string Describe(TrainCar car)
		{
			if (car == null)
			{
				return "секций=0 (вагона нет)";
			}
			StringBuilder sb = new StringBuilder();
			sb.Append("секций=").Append(SectionCount(car));
			sb.Append(" MU=").Append(HasMultipleUnit(car) ? "есть" : "НЕТ");
			sb.Append(' ').Append(MuEngaged(car) ? "соединены" : "НЕ соединены");

			List<TrainCar> group = Group(car);
			if (group.Count > 1)
			{
				sb.Append(" в группе:");
				for (int i = 0; i < group.Count; i++)
				{
					sb.Append(' ').Append(Name(group[i]))
						.Append(i == 0 ? "(голова)" : "");
				}
			}
			else
			{
				TrainCar coupled = CoupledTe3Neighbour(car);
				if (coupled != null)
				{
					sb.Append(" | ФИЗИЧЕСКИ СЦЕПЛЕН с ").Append(Name(coupled))
						.Append(", но MU-кабель не соединён.")
						.Append(" Считаем секций=1. Обычно нужна лицензия")
						.Append(" Multiple-Unit: DV соединяет MU-кабели только")
						.Append(" при её наличии.");
				}
				else
				{
					TrainCar anyCoupled = CoupledNeighbour(car);
					if (anyCoupled != null)
					{
						sb.Append(" | сцеплен с ").Append(Name(anyCoupled))
							.Append(" (не ТЭ-3, секцией не считается)");
					}
					else
					{
						sb.Append(" | одиночная секция");
					}
				}
			}
			return sb.ToString();
		}

		public static string Name(TrainCar car)
		{
			if (car == null)
			{
				return "<нет>";
			}
			return car.gameObject != null ? car.gameObject.name : "<уничтожен>";
		}

		// ------------------------------------------------------------------
		// Событие MU
		// ------------------------------------------------------------------

		// Подписка ровно один раз за жизнь мода: событие статическое, и без
		// флага повторная регистрация секции добавила бы второй обработчик.
		private static void HookMu()
		{
			if (muHooked)
			{
				return;
			}
			muHooked = true;
			MultipleUnitCable.AnyConnectionChanged += OnMuConnectionChanged;
			TE3Log.Write("SECT", "подписка на MU-кабели выполнена");
		}

		// Сработает и на автосцепке, и на расцепке, и на соединении
		// радиомостом. Пишем обе машины: обычно вторая секция появляется
		// в этот момент, и по логу видно, что мод её увидел.
		private static void OnMuConnectionChanged(bool connected, MultipleUnitCable a, MultipleUnitCable b)
		{
			try
			{
				TrainCar carA = a != null && a.muModule != null ? a.muModule.train : null;
				TrainCar carB = b != null && b.muModule != null ? b.muModule.train : null;
				if (!IsTe3(carA) && !IsTe3(carB))
				{
					return;
				}
				Prune();
				if (connected)
					TryRegisterConnectedPair(carA);
				TE3Log.Write("SECT",
					(connected ? "MU-кабель СОЕДИНЁН: " : "MU-кабель РАЗЪЕДИНЁН: ")
					+ Name(carA) + " <-> " + Name(carB)
					+ " | ТЭ-3 в мире: " + Cars.Count
					+ " | A: " + Describe(carA)
					+ " | B: " + Describe(carB));
			}
			catch (Exception ex)
			{
				TE3Log.Write("SECT", "ошибка обработки MU-события: " + ex.Message);
			}
		}
	}
}
