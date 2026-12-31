using System;
using System.Reflection;
using DV.Simulation.Cars;
using HarmonyLib;
using UnityEngine;
using UnityModManagerNet;

namespace TE3Logic
{
	// Починка F7/F8 в стороннем моде UtilitiesMod.
	//
	// Ошибка в Player.log:
	//
	//   MissingFieldException: Field 'TrainCar.isEligibleForSleep' not found.
	//   at UtilitiesMod.UtilitiesMod.Update () [0x00043]
	//   at UtilitiesMod.UtilitiesMod.Update () [0x0001b]
	//
	// Разбираем по декомпилятору UtilitiesMod.dll:
	//
	//   private void Update()
	//   {
	//       if (Input.GetKey((KeyCode)288)) ApplyForceToTrain(-100000f * ...);  // F7
	//       if (Input.GetKey((KeyCode)289)) ApplyForceToTrain( 100000f * ...);  // F8
	//   }
	//
	//   public static void ApplyForceToTrain(float force)
	//   {
	//       ... if (val2.isEligibleForSleep) val2.ForceOptimizationState(false, false);
	//   }
	//
	// То есть Update() — это ровно два блока с F7/F8, а падает он на
	// вызове ApplyForceToTrain. Смещения 0x1b и 0x43 в стеке — как раз
	// эти два одинаковых блока. Никакой другой логики в Update() нет:
	// это последний метод перед конструктором, строки 806-816 из 840.
	//
	// Причина: мод собран против версии игры, где isEligibleForSleep было
	// полем. Сейчас TrainCar объявляет его свойством
	//
	//   public bool isEligibleForSleep { get; private set; }
	//
	// Переписать обращение к полю на геттер можно только транспилером, а
	// он здесь недоступен: в 0Harmony.dll 2.3.6 из игры все типы
	// Mono.Cecil внутренние, а Mono.Cecil.dll рядом с игрой нет. Поэтому
	// вместо правки одной инструкции пропускаем Update() целиком и
	// выполняем его работу сами — один в один, включая проверку типа
	// вагона и требование SimController.
	public static class UtilitiesModTrainPushFix
	{
		public const string HarmonyId = "te3.utilities.f78";

		// Типы вагонов, для которых мод вообще толкает поезд.
		// Ровно те же значения, что проверяет оригинал.
		private const int CarTypeLocomotiveA = 10;
		private const int CarTypeLocomotiveB = 20;
		private const int CarTypeLocomotiveC = 40;
		private const int CarTypeLocomotiveD = 50;
		private const int CarTypeLocomotiveE = 60;

		private const string UtilitiesId = "Utilities";
		private static bool subscribed;
		private static bool patched;
		private static bool described;

		public static void Connect()
		{
			if (subscribed)
				return;
			UnityModManager.toggleModsListen += OnModToggled;
			subscribed = true;
			var utilities = UnityModManager.FindMod(UtilitiesId);
			if (utilities != null && utilities.Active)
				TryPatch(utilities.Assembly);
		}

		private static void OnModToggled(UnityModManager.ModEntry entry, bool active)
		{
			if (active && entry.Info.Id == UtilitiesId)
				TryPatch(entry.Assembly);
		}

		private static void TryPatch(Assembly assembly)
		{
			if (patched || assembly == null)
				return;
			try
			{
				Type type = assembly.GetType("UtilitiesMod.UtilitiesMod", throwOnError: false);
				MethodInfo update = type?.GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
				if (update == null)
				{
					TE3Log.Write("F78", "НЕ УДАЛОСЬ: у UtilitiesMod нет метода Update");
					return;
				}
				Harmony harmony = new Harmony(HarmonyId);
				harmony.Patch(update, prefix: new HarmonyMethod(AccessTools.Method(typeof(UtilitiesModTrainPushFix), nameof(Prefix))));
				patched = true;
				TE3Log.Write("F78", "F7/F8 UtilitiesMod починены: Update пропускается,"
					+ " толкание выполняет TE3 (ошибка isEligibleForSleep больше не будет)");
			}
			catch (Exception e)
			{
				TE3Log.Write("F78", "ОШИБКА патча UtilitiesMod: " + e);
			}
		}

		// Полная замена Update() оригинального мода.
		//
		// Возвращать false обязательно. Пока префикс объявлен void,
		// оригинальный Update() продолжает выполняться после него и
		// падает внутри уже на своём обращении к isEligibleForSleep.
		// Именно это было в Player.log: стек указывал на
		// Update_Patch1, то есть на наш же префикс, а ошибка прилетала
		// из тела оригинала, которое мы не пропустили.
		private static bool Prefix()
		{
			if (Te3Net.IsAuthority)
			{
				TryPush(-1f);
				TryPush(1f);
			}
			return false;
		}

		private static void TryPush(float sign)
		{
			// KeyCode 288 = F7 (вперёд-назад назад), 289 = F8, 304 = LeftShift.
			KeyCode key = sign < 0f ? (KeyCode)288 : (KeyCode)289;
			if (!Input.GetKey(key))
			{
				return;
			}
			// Shift — ускоренный режим, как в оригинале.
			float force = 100000f * (Input.GetKey((KeyCode)304) ? 3f : 1f) * sign;
			try
			{
				TrainCar car = PlayerManager.Car;
				if (car == null)
				{
					return;
				}
				var cutout = DetachableHandle.Find(car, DetachableHandle.Kind.BrakeCutout);
				if (cutout != null && cutout.UsesInteractionKey(key))
					return;
				int carType = (int)car.carType;
				if (!IsLocomotive(carType))
				{
					// Оригинал для не-локомотивов ничего не делает.
					Describe("вагон не локомотив, carType=" + carType);
					return;
				}
				// В оригинале дальше идёт проверка SimController: без него
				// толкания не было. У ТЭ-3 он есть.
				SimController sim = car.GetComponent<SimController>();
				if (sim == null)
				{
					Describe("у вагона нет SimController, толкание пропущено");
					return;
				}
				Describe("толкаем: carType=" + carType + " SimController=есть");

				// Здесь читаем свойство, а не поле — в этом и была поломка.
				if (car.isEligibleForSleep)
				{
					car.ForceOptimizationState(false, false);
				}

				// Формула оригинала, дословно (ApplyForceToTrain, строки 786-798
			// декомпиляции):
			//
			//   num2 = force > 0 ? 1 : -1
			//   num3 = num2 * (mass + |force|) / Bogies.Length
			//   для каждой тележки Bogies[j].ApplyForce(num3)
			//
			// Знак берётся из num2, а не из самого force: у F7 force
			// отрицательный, иначе вагоны толкались бы только вперёд.
			float mass = 0f;
			System.Collections.Generic.List<TrainCar> cars = car.trainset.cars;
			if (cars != null)
			{
				for (int i = 0; i < cars.Count; i++)
				{
					mass += cars[i].massController.TotalMass;
				}
			}
			Bogie[] bogies = car.Bogies;
			if (bogies == null || bogies.Length == 0)
			{
				return;
			}
			int dirSign = force > 0f ? 1 : -1;
			float perBogie = dirSign * (mass + Mathf.Abs(force)) / bogies.Length;
			for (int i = 0; i < bogies.Length; i++)
			{
				bogies[i].ApplyForce(perBogie);
			}
			}
			catch (Exception e)
			{
				TE3Log.Write("F78", "не удалось толкнуть поезд: " + e.GetType().Name + " " + e.Message);
			}
		}

		private static bool IsLocomotive(int carType)
		{
			return carType == CarTypeLocomotiveA || carType == CarTypeLocomotiveB
				|| carType == CarTypeLocomotiveC || carType == CarTypeLocomotiveD
				|| carType == CarTypeLocomotiveE;
		}

		private static void Describe(string what)
		{
			if (described)
			{
				return;
			}
			described = true;
			TE3Log.Write("F78", what);
		}

		public static void Unpatch()
		{
			if (subscribed)
			{
				UnityModManager.toggleModsListen -= OnModToggled;
				subscribed = false;
			}
			if (!patched)
				return;
			try
			{
				Harmony harmony = new Harmony(HarmonyId);
				harmony.UnpatchAll(HarmonyId);
			}
			catch
			{
				// при выгрузке мода не важно
			}
			patched = false;
		}
	}

}
