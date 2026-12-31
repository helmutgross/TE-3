using System;
using System.Collections.Generic;
using UnityEngine;
using DV;

namespace TE3Logic
{
	public enum Te3CabCommand : byte
	{
		CombineCock,
		AcknowledgeVigilance,
		StartSecondSection,
		Movement,
		TrainBrake,
		Reverser
	}

	// Мост между основной логикой ТЭ-3 и сетевым слоем.
	//
	// Основная сборка про мультиплеер не знает ничего: она лишь спрашивает
	// Te3Net.IsAuthority перед записью в порты и визуал и отдаёт адаптеру
	// изменения рукояток. Всё, что зависит от Multiplayer, живёт в отдельной
	// сборке TE3Logic.Multiplayer (грузится рефлексией) — она и заполняет
	// адаптер. Без мультиплеера адаптер null, IsAuthority=true, и поведение
	// мода не меняется.
	public interface IHandleNetAdapter
	{
		// Локальный игрок изменил состояние рукоятки (взял/поставил/убрал).
		// Клиент шлёт намерение хосту, хост применяет у себя и рассылает всем.
		void OnLocalHandleChanged(DetachableHandle handle);
		void ApplyHostHandleIntent(DetachableHandle handle, DetachableHandle.HandleState previousState, int previousOwner);

		// Авторитетное состояние рукоятки, известное адаптеру: нужно для
		// присоединившихся позже и после пересборки интерьера.
		bool TryGetAuthoritative(TrainCar car, DetachableHandle.Kind kind,
			out DetachableHandle.HandleState state, out int owner);

		// Поза удалённого игрока (для прокси-меша "в руках").
		// Реализация живёт в TE3Logic.Multiplayer (знает IPlayer).
		bool TryGetPlayerPose(int playerId, out Vector3 pos, out float rotY);

		// Отправить позицию комбинированного крана на сервер (клиент только).
		// netId вагона резолвит адаптер в MP-сборке — основная сборка не
		// зависит от MultiplayerAPI.
		void SendCombineCock(TrainCar car, byte position);
		void SendCabButton(TrainCar car, Te3CabCommand command, bool pressed);
		void SendCabPosition(TrainCar car, Te3CabCommand command, byte position);

		bool TryTransferHandle(DetachableHandle handle, TrainCar destination);
	}

	public static class Te3Net
	{
		// Мультиплеер активен: мы хост или клиент в сети.
		public static bool MultiplayerActive { get; private set; }

		// Мы считаем симуляцию ТЭ-3 (хост, выделенный сервер либо одиночная
		// игра). Если false — мы клиент: порты и визуал не пишем, только
		// отображаем присланное сетью.
		public static bool IsAuthority { get; private set; } = true;

		// Идентификатор локального игрока (-1 — вне мультиплеера, 0xFF —
		// «никто» в адресации рукояток).
		public const int NoPlayer = -1;

		public static int LocalPlayerId { get; private set; } = NoPlayer;

		// Заполняется сборкой TE3Logic.Multiplayer при загрузке.
		public static IHandleNetAdapter HandleAdapter;

		// Только на время применения базового сетевого пакета или записи стрелки.
		[ThreadStatic] public static TE3_395_Behavior NetworkGaugeRecipient;
		[ThreadStatic] public static object ClientGaugeWritePort;

		// Авторитетный режим съёмных рукояток задаёт хост: иначе у клиента
		// с выключенной опцией рукоятки просто нет, и синхронизировать нечего.
		public static bool HandleModeKnown;

		public static bool HostReverserHandle;

		public static bool HostBrakeHandle;
		public static TE3ModSettings HostSimulationSettings { get; set; }
		public static TE3ModSettings SimulationSettings => IsClient ? HostSimulationSettings ?? Main.Settings : Main.Settings;

		// Владелец кабины: instanceID вагона -> playerId.
		// Заполняет TE3Logic.Multiplayer по IPlayer.OccupiedCar
		// (первый occupant wins). Пустая кабина — NoPlayer.
		private static readonly Dictionary<int, int> cabOwners =
			new Dictionary<int, int>();
		private static readonly Dictionary<int, int> locomotiveOwners = new Dictionary<int, int>();
		private static readonly HashSet<int> tractionEnabled = new HashSet<int>();

		public static bool IsClient
		{
			get { return MultiplayerActive && !IsAuthority; }
		}

		public static Te3CabCommand? CommandForPort(string id)
		{
			switch (id)
			{
				case "Combine367.EXT_IN":
				case "Combine367": return Te3CabCommand.CombineCock;
				case "RB1.EXT_IN": return Te3CabCommand.AcknowledgeVigilance;
				case "Start_2section":
				case "Start_2section.EXT_IN": return Te3CabCommand.StartSecondSection;
				case "Dvizenie.EXT_IN": return Te3CabCommand.Movement;
				case "brake.EXT_IN":
				case "TrainBrake.EXT_IN": return Te3CabCommand.TrainBrake;
				case "reverser.CONTROL_EXT_IN":
				case "reverser.EXT_IN":
				case "ext_reverser.EXT_IN": return Te3CabCommand.Reverser;
				default: return null;
			}
		}

		public static bool IsPositionCommand(Te3CabCommand command) =>
			command == Te3CabCommand.CombineCock || command == Te3CabCommand.TrainBrake || command == Te3CabCommand.Reverser;

		public static void Configure(bool active, bool authority, int localPlayerId)
		{
			MultiplayerActive = active;
			IsAuthority = authority;
			LocalPlayerId = localPlayerId;
		}

		// Нужна ли на вагоне рукоятка этого типа. Пока авторитетный режим
		// неизвестен (нет мультиплеера или хост ещё не прислал настройки),
		// работает локальная настройка.
		public static bool WantsHandle(DetachableHandle.Kind kind)
		{
			if (HandleModeKnown)
			{
				return kind == DetachableHandle.Kind.Reverser
					? HostReverserHandle
					: HostBrakeHandle;
			}
			if (IsClient)
				return false;

			if (Main.Settings == null)
			{
				return false;
			}
			return kind == DetachableHandle.Kind.Reverser
				? Main.Settings.RemovableReverserHandle
				: Main.Settings.RemovableBrakeHandle;
		}

		public static void ConfigureHandleMode(bool known, bool reverser, bool brake)
		{
			HandleModeKnown = known;
			HostReverserHandle = reverser;
			HostBrakeHandle = brake;
		}

		public static void Reset()
		{
			Te3Clock.ResetTime();
			MultiplayerActive = false;
			IsAuthority = true;
			LocalPlayerId = NoPlayer;
			HandleAdapter = null;
			HandleModeKnown = false;
			HostReverserHandle = false;
			HostBrakeHandle = false;
			HostSimulationSettings = null;
			cabOwners.Clear();
			locomotiveOwners.Clear();
			tractionEnabled.Clear();
		}

		// Полная замена таблицы владельцев (зовёт сетевой слой раз в ~0.5с).
		public static void SetCabOwners(Dictionary<int, int> owners)
		{
			cabOwners.Clear();
			if (owners != null)
			{
				foreach (KeyValuePair<int, int> kv in owners)
				{
					cabOwners[kv.Key] = kv.Value;
				}
			}
		}

		public static bool TryGetCabOwner(TrainCar car, out int owner)
		{
			owner = NoPlayer;
			if (car == null)
			{
				return false;
			}
			return cabOwners.TryGetValue(car.GetInstanceID(), out owner);
		}

		public static void SetCabOwner(TrainCar car, int owner)
		{
			int id = car.GetInstanceID();
			if (owner == NoPlayer)
				cabOwners.Remove(id);
			else
				cabOwners[id] = owner;
		}

		public static void SetLocomotiveAccess(TrainCar car, bool pairReady, int owner, bool canUseTraction)
		{
			int id = car.GetInstanceID();
			if (pairReady || owner != NoPlayer)
				locomotiveOwners[id] = owner;
			else
				locomotiveOwners.Remove(id);
			if (canUseTraction)
				tractionEnabled.Add(id);
			else
				tractionEnabled.Remove(id);
		}

		public static bool CanHandleLocomotive(TrainCar car, DetachableHandle.Kind kind)
		{
			if (!MultiplayerActive)
				return true;
			if (car == null || LocalPlayerId == NoPlayer
				|| !locomotiveOwners.TryGetValue(car.GetInstanceID(), out int owner))
				return false;
			return owner == LocalPlayerId
				|| (owner == NoPlayer && kind == DetachableHandle.Kind.BrakeCutout);
		}

		public static bool LocomotiveHasOwner(TrainCar car)
		{
			return !MultiplayerActive || (car != null
				&& locomotiveOwners.TryGetValue(car.GetInstanceID(), out int owner) && owner != NoPlayer);
		}

		public static bool LocomotiveCanUseTraction(TrainCar car)
		{
			return !MultiplayerActive || (car != null && tractionEnabled.Contains(car.GetInstanceID()));
		}

		// Можно ли локальному игроку вводить в этой кабине.
		// Вне MP — да. В MP — да, если владелец неизвестен/кабина
		// пуста/владелец это мы. Иначе пишет только владелец, остальные
		// смотрят (иначе два игрока в одной кабине дерутся за EXT_IN).
		public static bool IsCabInputAllowed(TrainCar car)
		{
			if (!MultiplayerActive)
			{
				return true;
			}
			if (car == null)
			{
				return false;
			}
			int owner;
			if (!cabOwners.TryGetValue(car.GetInstanceID(), out owner))
			{
				return IsAuthority;
			}
			if (owner == NoPlayer)
			{
				return IsAuthority;
			}
			return owner == LocalPlayerId;
		}
	}
}
