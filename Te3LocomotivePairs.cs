using System;
using System.Collections.Generic;
using DV.UserManagement;
using DV.Utils;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace TE3Logic
{
	public static class Te3LocomotivePairs
	{
		private const string PartnerSaveKey = "te3PartnerGuid";
		private static readonly Dictionary<Guid, Guid> partners = new Dictionary<Guid, Guid>();

		public static Guid SectionId(TrainCar car)
		{
			Guid id;
			return car != null && car.logicCar != null && Guid.TryParse(car.CarGUID, out id)
				? id : Guid.Empty;
		}

		public static bool TryGetPair(TrainCar car, out Guid pairId, out Guid partnerId)
		{
			Guid id = SectionId(car);
			pairId = Guid.Empty;
			partnerId = Guid.Empty;
			if (id == Guid.Empty || !partners.TryGetValue(id, out partnerId))
				return false;
			pairId = id.CompareTo(partnerId) < 0 ? id : partnerId;
			return true;
		}

		public static void Register(TrainCar first, TrainCar second)
		{
			if (Te3Sections.IsTe3(first) && Te3Sections.IsTe3(second))
				Register(SectionId(first), SectionId(second));
		}

		private static void Register(Guid first, Guid second)
		{
			if (first == Guid.Empty || second == Guid.Empty || first == second)
				return;
			Guid existing;
			if ((partners.TryGetValue(first, out existing) && existing != second)
				|| (partners.TryGetValue(second, out existing) && existing != first))
				return;
			partners[first] = second;
			partners[second] = first;
		}

		internal static void Reset()
		{
			partners.Clear();
		}

		private static void ApplySpawnHandbrake(TrainCar car)
		{
			if (Te3Net.IsAuthority && Te3Sections.IsTe3(car) && car.brakeSystem != null
				&& car.brakeSystem.hasHandbrake && car.brakeSystem.handbrakePosition < 1f)
				car.brakeSystem.SetHandbrakePosition(1f);
		}

		[HarmonyPatch(typeof(CarSpawner), nameof(CarSpawner.SpawnCar))]
		private static class SpawnSectionPatch
		{
			private static void Postfix(TrainCar __result, bool uniqueCar)
			{
				if (!uniqueCar)
					ApplySpawnHandbrake(__result);
			}
		}

		[HarmonyPatch(typeof(TrainCar), nameof(TrainCar.SetupHandbrakesOnManualSpawn))]
		private static class ManualSpawnHandbrakePatch
		{
			private static bool Prefix(TrainCar __instance)
			{
				if (!Te3Sections.IsTe3(__instance))
					return true;
				ApplySpawnHandbrake(__instance);
				return false;
			}
		}

		[HarmonyPatch(typeof(CarSpawner), nameof(CarSpawner.SpawnCars))]
		private static class SpawnPairPatch
		{
			private static void Prefix(ref CarSpawner.SpawnData spawnData, bool playerSpawnedCars,
				bool uniqueSpawnedCars, out bool __state)
			{
				__state = false;
				var cars = spawnData.carData;
				if (cars == null || cars.Length != 2 || uniqueSpawnedCars || !Te3Net.IsAuthority)
					return;

				int first = SectionVariant(cars[0].prefab);
				int second = SectionVariant(cars[1].prefab);
				if (!((first == 1 && second == 2) || (first == 2 && second == 1)))
					return;

				string mode = SingletonBehaviour<UserManager>.Instance?.CurrentUser?.CurrentSession?.GameMode;
				if (mode != "FreeRoam" && (mode != "Career" || playerSpawnedCars))
				{
					TE3Log.WriteFile("TE3-SPAWN", $"Группа TE-3 + TE3B, режим={mode ?? "не определён"}, путь={spawnData.track?.name}");
					return;
				}

				__state = true;
				OrientSectionB(ref spawnData, first == 2 ? 0 : 1);
			}

			private static void OrientSectionB(ref CarSpawner.SpawnData spawnData, int sectionB)
			{
				var cars = spawnData.carData;
				if (UnityEngine.Vector3.Dot(cars[0].forward, cars[1].forward) <= 0f)
					return;
				var spawnB = cars[sectionB];
				// Спавнер выставит кузов и обе тележки в новом направлении.
				// Флаг также определяет, какая сцепка окажется внешней.
				spawnB.forward = -spawnB.forward;
				spawnB.orientationReversed = !spawnB.orientationReversed;
				spawnData.carData = (CarSpawner.CarSpawnData[])cars.Clone();
				spawnData.carData[sectionB] = spawnB;
			}

			private static void Postfix(List<TrainCar> __result, CarSpawner.SpawnData spawnData, bool __state)
			{
				if (__result == null || __result.Count != 2 || !Te3Net.IsAuthority)
					return;

				Register(__result[0], __result[1]);
				if (!__state || __result[0] == null || __result[1] == null)
					return;

				string trackId = spawnData.track != null ? spawnData.track.name : "?";
				var (station, _) = StationController.GetStationAndTrackByTrackID(trackId);
				string stationName = station != null ? station.stationInfo?.Name ?? trackId : trackId;
				float direction = UnityEngine.Vector3.Dot(__result[0].transform.forward, __result[1].transform.forward);
				TE3Log.WriteFile("TE3-SPAWN", $"ТЭ-3 появился | станция={stationName} | путь={trackId}"
					+ $" | секции={__result[0].ID}/{__result[1].ID} | направления={(direction < 0f ? "встречные" : "одинаковые")}");
			}

			private static int SectionVariant(UnityEngine.GameObject prefab)
			{
				var car = prefab != null ? prefab.GetComponentInChildren<TrainCar>(true) : null;
				string name = car != null ? car.name : prefab != null ? prefab.name : null;
				switch (name)
				{
					case "TE-3":
					case "TE-3(Clone)": return 1;
					case "TE3B":
					case "TE-3B":
					case "TE3B(Clone)":
					case "TE-3B(Clone)": return 2;
					default: return 0;
				}
			}
		}
		[HarmonyPatch(typeof(CarsSaveManager), nameof(CarsSaveManager.GetCarSaveData))]
		private static class SavePairPatch
		{
			private static void Postfix(TrainCar car, JObject __result)
			{
				if (__result == null || !TryGetPair(car, out _, out Guid partner))
					return;
				var modState = __result["modCarState"] as JObject;
				if (modState == null)
				{
					modState = new JObject();
					__result["modCarState"] = modState;
				}
				modState[PartnerSaveKey] = partner.ToString("D");
			}
		}

		[HarmonyPatch(typeof(CarsSaveManager), nameof(CarsSaveManager.RestoreCarState))]
		private static class RestorePairPatch
		{
			private static void Postfix(TrainCar spawnedCar, JObject modCarState)
			{
				if (!Te3Sections.IsTe3(spawnedCar))
					return;
				var partner = modCarState?[PartnerSaveKey] as JValue;
				if (partner != null && Guid.TryParse(partner.Value as string, out Guid id))
					Register(SectionId(spawnedCar), id);
			}
		}
	}
}
