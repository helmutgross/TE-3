using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using DV.CabControls;
using DV.CabControls.Spec;
using DV.CabControls.VRTK;
using DV.Interaction;
using DV.InventorySystem;
using DV.Items;
using DV.Localization;
using DV.ThingTypes;
using DV.Utils;
using DV.VR;
using DV.VRTK_Extensions;
using VRTK;
using VRTK.GrabAttachMechanics;
namespace TE3Logic
{
	// Съёмная рукоятка рычага в кабине ТЭ-3. Одна реализация на два рычага:
	// реверсор и отсечка тормоза.
	//
	// В VR рукоятка живёт в настоящем инвентаре игры: клон меша лежит в
	// слоте рюкзака, оттуда её достают обычным кликом (штатныйEquip →
	// ForceGrab в руку), и туда же складывают. Меш в кабине при этом
	// остаётся мешем кабины и никогда не покидает иерархию интерьера —
	// инвентарь работает только с клоном, поэтому выгрузка кабины и
	// инвентарь друг друга не ломают.
	//
	// Инвентарь требует от предмета полный стек: ItemBase (иначе
	// AssignInventoryLayer падает с NRE), ControlSpec/Spec.Item (для
	// коллизий), InventoryItemSpec (иконка и имя в слоте) и
	// VRTK_InteractableObject (иначе equip не может схватить предмет в
	// руку). Всё это ставится на клон при его сборке.
	//
	// Без VR ничего не меняется: клон не создаётся, инвентарь не трогается,
	// рукояткой управляют клавиши, как и раньше.
	//
	// Поза «в руках» (клавиатурный режим) берётся у игровой рации:
	// NonVRRig.attachPoint плюс якорь предмета, чтобы рукоятка висела перед
	// лицом ровно на той же дистанции, на которой игра держит рацию.
	//
	// Родной инвентарь DV для этого не годится: предмет там обязан быть
	// полноценным DV.CabControls.ItemBase со ссылкой InventoryItemSpec,
	// которую проставляет только штатная инстанцировка игры. Проверено
	// экспериментом — и пустой значок, и клон настоящего предмета заканчиваются
	// состоянием «брошен». Поэтому здесь свой слот на один предмет.
	//
	// Меш рукоятки остаётся тем же самым объектом кабины, мы его только
	// переносим между гнездом и камерой. Никаких копий и дубликатов.
	//
	// Пока рукоятка не в гнезде, порт рычага удерживается в безопасном
	// значении: у реверсора это нейтраль, у отсечки — «не отсечено».
	public class DetachableHandle : MonoBehaviour
	{
		public enum Kind
		{
			Reverser,
			BrakeCutout
		}
		public enum HandleState
		{
			Stored,
			Carried,
			Installed_Unlocked,   // в гнезде, но ТМ разряжена — стопор не зафиксирован
			Installed_Locked      // в гнезде, ТМ заряжена — стопор удерживает рукоятку
		}
		// Состояние рукоятки нужно снаружи: по нему выбирается ведущая
		// секция ТЭ-3. Вставлена рукоятка 367 — секция ведущая, снята —
		// вторая. Само положение крана при этом не важно, важно только
		// вставлена ли рукоятка в гнездо.
		public HandleState State { get { return state; } }
		// Рукоятка физически в гнезде (оба варианта: заблокирована и нет).
		public bool Installed { get { return state == HandleState.Installed_Locked || state == HandleState.Installed_Unlocked; } }
		// Давление в ТМ фиксирует вставленную рукоятку от извлечения.
		public bool IsFullyInstalled { get { return state == HandleState.Installed_Locked; } }
		// Машинист держит рычаг прямо сейчас. Пока это так, внешнее
		// восстановление позиции (после перезагрузки кабины) обязано
		// уступать вводу: иначе порт каждые 20 мс отбрасывает рычаг
		// назад в нейтраль, и рукоятка «не двигается».
		public bool LeverGrabbed
		{
			get
			{
				if (lever == null)
				{
					return false;
				}
				try
				{
					return lever.IsGrabbed();
				}
				catch (Exception)
				{
					return false;
				}
			}
		}
		// Ручка отсечки лежит на том же вагоне, что и гнездо, поэтому искать
		// надо среди компонентов вагона, а не в интерьере: кабина может быть
		// не загружена, а состояние рукоятки мы знать должны всегда.
		private sealed class CabHandles
		{
			public DetachableHandle Reverser;
			public DetachableHandle BrakeCutout;
		}

		private static readonly ConditionalWeakTable<TrainCar, CabHandles> handlesByCar =
			new ConditionalWeakTable<TrainCar, CabHandles>();

		public static DetachableHandle Find(TrainCar target, Kind kind)
		{
			if (target == null || !handlesByCar.TryGetValue(target, out var handles))
				return null;
			var handle = kind == Kind.Reverser ? handles.Reverser : handles.BrakeCutout;
			return handle != null ? handle : null;
		}
		// Удобная обёртка: рукоятка 367 вставлена в гнездо этой секции.
		public static bool CutoutHandleInstalled(TrainCar target)
		{
			DetachableHandle handle = Find(target, Kind.BrakeCutout);
			return handle != null && handle.Installed;
		}
		public static DetachableHandle Create(TrainCar target, Kind kind)
		{
			DetachableHandle component = target.gameObject.AddComponent<DetachableHandle>();
			component.kind = kind;
			var handles = handlesByCar.GetValue(target, _ => new CabHandles());
			if (kind == Kind.Reverser)
				handles.Reverser = component;
			else
				handles.BrakeCutout = component;
			return component;
		}
		// --- Сетевой интерфейс (использует TE3Logic.Multiplayer) ---
		public Kind NetKind
		{
			get { return kind; }
		}
		public HandleState NetState
		{
			get { return state; }
		}
		public int NetOwner
		{
			get { return netOwner; }
		}
		// Вагон, к которому прикреплена рукоятка (для сетевой адресации).
		public TrainCar Car
		{
			get { return car; }
		}
		// Применить присланное извне состояние и перестроить визуал.
		// Локальный ввод при этом не трогаем — рукоятку двигает сеть.
		public void NetApply(HandleState newState, int owner)
		{
			bool transferPending = VrTransferPending;
			bool declinedTransfer = transferPending && newState == HandleState.Carried
				&& owner == Te3Net.LocalPlayerId;
			VrTransferPending = false;
			netApplying = true;
			try
			{
				bool releaseVrGrip = vrMode && state == HandleState.Carried && netOwner == Te3Net.LocalPlayerId
					&& (newState != HandleState.Carried || owner != Te3Net.LocalPlayerId);
				bool hadCloneInHand = releaseVrGrip && cloneInHand;
				if (releaseVrGrip)
				{
					if (vrGrab != null && vrGrab.IsGrabbed())
						vrGrab.ForceStopInteracting();
					if (cloneGrab != null && cloneGrab.IsGrabbed())
						cloneGrab.ForceStopInteracting();
					vrHeld = false;
					vrUngrabPending = false;
					vrStowPending = false;
				}
				// Сетевое состояние — авторитетное. Без этой строки поле
				// state оставалось локальным, и Apply() рисовала меш по
				// СВОЕМУ состоянию: вставленный другим игроком реверсор
				// или отсечка на клиенте так и оставались спрятанными в
				// гнезде (state=Stored -> SetActive(false)). Проверено
				// в игре 04.12.2026: рукоятку вставляли, а со стороны
				// её не было видно.
				if (state != newState)
				{
					state = newState;
					TE3Log.Write(logTag, "сеть: состояние=" + StateName()
						+ ", владелец=" + owner);
				}
				netOwner = owner;
				if (kind == Kind.BrakeCutout && Installed)
					cutoutStopperLocked = newState == HandleState.Installed_Locked;
				netRemoteCarried = newState == HandleState.Carried
					&& owner != Te3Net.LocalPlayerId;
				lastLocalState = newState;
				// Хост получает свой же пакет обратно — броадкаст
				// всем (excludeSelf=false). Сброс cloneInHand на
				// СВОЕМ же эхе ломал VR-модель: меш кабины
				// ехал в позу «в руках».
				// Сбрасываем только если рукоятка
				// чужая или не в руках у нас.
				bool mine = owner == Te3Net.LocalPlayerId
					|| (owner == Te3Net.NoPlayer && !Te3Net.MultiplayerActive);
				if (!mine || newState != HandleState.Carried)
				{
					cloneInHand = false;
				}
				Apply();
				if (releaseVrGrip && !transferPending && (newState == HandleState.Stored || (hadCloneInHand && !mine)))
					PutCloneToInventory();
				if (vrMode && mine && Installed)
				{
					TakePersonalClone();
					HidePersonalClone();
				}
			}
			finally
			{
				netApplying = false;
			}
			if (declinedTransfer && state == HandleState.Carried)
				StowToInventory("VR: перенос отклонён, рукоятка возвращена в инвентарь");
		}

		public void ClearNetworkOwner(int previousLocalPlayerId)
		{
			if (netOwner == Te3Net.NoPlayer && !netRemoteCarried)
				return;
			HandleState localState = state == HandleState.Carried && netOwner != previousLocalPlayerId
				? HandleState.Stored : state;
			NetApply(localState, Te3Net.NoPlayer);
		}
		// Спросить у сети актуальное состояние (для поздних подключений и
		// после пересборки интерьера) и применить, если оно отличается.
		private void ApplyAuthoritativeIfAny()
		{
			IHandleNetAdapter adapter = Te3Net.HandleAdapter;
			if (adapter == null || car == null)
			{
				return;
			}
			HandleState networkState;
			int owner;
			if (!adapter.TryGetAuthoritative(car, kind, out networkState, out owner))
			{
				return;
			}
			if (networkState != state
				|| (networkState == HandleState.Carried && owner != netOwner))
			{
				NetApply(networkState, owner);
			}
		}
		// Согласовать наличие рукояток на всех ТЭ-3 с авторитетным режимом.
		// Вызывается сетевым слоем: хост мог включить/выключить съёмные
		// рукоятки иначе, чем клиент, да и настройки приходят уже после
		// спавна вагонов. Снятие идёт только у убранной рукоятки, чтобы не
		// вырвать её из рук или из гнезда.
		public static void SyncPresence()
		{
			if (!Te3Net.MultiplayerActive)
			{
				return;
			}
			Te3Sections.ForEachCar(SyncPresenceOnCar);
		}
		private static void SyncPresenceOnCar(TrainCar target)
		{
			if (target == null)
			{
				return;
			}
			SyncPresence(target, Kind.Reverser);
			SyncPresence(target, Kind.BrakeCutout);
		}
		private static void SyncPresence(TrainCar target, Kind handleKind)
		{
			DetachableHandle existing = Find(target, handleKind);
			bool want = Te3Net.WantsHandle(handleKind);
			if (want && existing == null)
			{
				Create(target, handleKind);
				TE3Log.Write("РУЧ", "рукоятка " + handleKind
					+ " добавлена по сети на " + Te3Sections.Name(target));
				return;
			}
			if (!want && existing != null && existing.state == HandleState.Stored)
			{
				UnityEngine.Object.Destroy(existing);
				TE3Log.Write("РУЧ", "рукоятка " + handleKind
					+ " убрана по сети на " + Te3Sections.Name(target));
			}
		}
		// Наведение точечное: пятно около 10 см в точке установки. Широкий конус
		// не годится — в кабине рычаги стоят рядом, и такой захватывал бы
		// соседние органы управления.
		private const float AimRadius = 0.10f;
		private const float AimMinDistance = 0.05f;
		private const float InstallDistance = 1.3f;
		private const float VrInstallDistance = 0.5f;
		private const float RemoveDistance = 1.6f;
		// Меш рукоятки — 5x16x1 см. В руках держим строго по центру взгляда
		// и на 45 см от лица, чтобы рукоятка всегда была ровно перед глазами.
		private static readonly Vector3 CarryLocalPos = new Vector3(0f, -0.06f, 0.45f);
		private static readonly Vector3 CarryLocalEuler = new Vector3(-90f, 0f, -12f);
		private const float CarryScale = 1.6f;
		// Слой Interactable на камере перехватывает наведение: луч захвата
		// упирается в собственную рукоятку. В руках предмет лежит на Default.
		private const string InteractableLayer = "Interactable";
		private const string WorldLayer = "Default";
		private const float PortPollInterval = 0.1f;
		// Подсказка всплывает один раз на 10 секунд при входе в кабину, чтобы
		// показать клавиши. Дальше всё делается по клавишам, без наведения.
		private const float HintSeconds = 10f;
		private static readonly KeyCode[] ReverserActionKeys =
		{
			KeyCode.F10, KeyCode.E, KeyCode.F, KeyCode.R, KeyCode.Q, KeyCode.G, KeyCode.X
		};
		private static readonly KeyCode[] ReverserStowKeys =
		{
			KeyCode.F9, KeyCode.H, KeyCode.B, KeyCode.I, KeyCode.O, KeyCode.K, KeyCode.N
		};
		private static readonly KeyCode[] BrakeActionKeys =
		{
			KeyCode.F7, KeyCode.E, KeyCode.F, KeyCode.R, KeyCode.Q, KeyCode.G, KeyCode.X
		};
		private static readonly KeyCode[] BrakeStowKeys =
		{
			KeyCode.F8, KeyCode.H, KeyCode.B, KeyCode.I, KeyCode.O, KeyCode.K, KeyCode.N
		};
		[SerializeField]
		private Kind kind = Kind.Reverser;
		private string leverRootName;
		private string socketName;
		private string handleName;
		private string portId;
		private string logTag;
		private string titleEn;
		private TrainCar car;
		private bool interiorHooked;
		private bool discovered;
		// Состояние живёт на компоненте, а не на меше: меш умирает вместе
		// с кабиной при выгрузке интерьера, состояние должно пережить это.
		// Изначально рукоятка убрана: в кабине она лежит в стопе, и доставать
		// её надо клавишей.
		private HandleState state = HandleState.Stored;
		private static readonly DetachableHandle[] personalVrHandles = new DetachableHandle[2];
		private static readonly GameObject[] parkedVrHandles = new GameObject[2];
		private bool hidePersonalClone;
		public bool VrTransferPending { get; private set; }
		private float nextCloneCheck;
		private int cloneCheckAfterFrame;
		// --- Сеть ---
		// Кто держит рукоятку: Te3Net.NoPlayer — никто, иначе id игрока.
		private int netOwner = Te3Net.NoPlayer;
		// Рукоятку держит ДРУГОЙ игрок: локально её не показываем и не
		// крутим камерой.
		private bool netRemoteCarried;
		// Идёт применение присланного состояния — не рассылаем его обратно.
		private bool netApplying;
		// Предыдущее локальное состояние: нужно, чтобы отличить установку
		// от снятия и не дать снять чужую рукоятку.
		private HandleState lastLocalState = HandleState.Stored;
		private GameObject interior;
		private Transform socket;
		private Transform handle;
		// Поза, в которой рукоятка стоит в гнезде. Снимаем в момент, когда
		// меш ещё в гнезде: рычаг могли повернуть, и восстановление старого
		// угла выкидывало рукоятку в нейтраль.
		private Transform installedParent;
		private Vector3 installedLocalPos;
		private Quaternion installedLocalRot;
		private Vector3 installedLocalScale;
		private int installedLayer;
		// Вторая рукоятка висит чуть правее и ниже первой: обе могут быть в
		// руках одновременно, и без сдвига мешы накладываются друг на друга.
		private static readonly Vector3 CutoutCarryOffset = new Vector3(0.08f, -0.03f, 0f);
		// --- VR ---
		private bool vrMode;
		private VRTK_InteractableObject_DV vrGrab;
		// Контроллер держит рукоятку прямо сейчас: в этот момент камере она
		// не следует, позией владеет VRTK.
		private bool vrHeld;
		private float vrHeldSince = -1f;
		// Разбор событий откладываем на следующий Update: они приходят из
		// середины VRTK-последовательности, а решение (установить или убрать)
		// принимается по позе уже после того, как VRTK вернул меш.
		private bool vrUngrabPending;
		private bool vrStowPending;
		// --- VR: клон для инвентаря ---
		// Инвентарь держит отдельный клон (меш + полный ItemBase-стек), меш
		// в кабине его не касается. cloneInHand — в руках именно клон, меш
		// в этот момент спрятан в гнезде.
		private GameObject cloneGo;
		private VRTK_InteractableObject_DV cloneGrab;
		private bool cloneInHand;
		// Ближайшая попытка положить клон в инвентарь: ретраи, если слоты
		// полны или инвентарь ещё не поднялся.
		private float cloneNextRegisterTry;
	// --- MP: прокси "в руках у другого игрока" ---
	// Общий меш прячем (Apply при netRemoteCarried), а взамен показываем
	// лёгкий визуальный дубликат перед аватаром владельца. Без физики,
	// VRTK и инвентаря — только MeshFilter+MeshRenderer, чтобы второй
	// игрок видел рукоятку в руках у того, кто её держит.
	// Меш и материалы кэшируем статически при первой же discovery: прокси
	// обязан строиться и когда кабина этой секции не загружена (игрок
	// стоит в другой секции или снаружи) — иначе чужую рукоятку в руках
	// не видно никогда. Ассеты бандла живут всю сессию, кэш не протухает.
	private GameObject remoteProxy;
	private static Mesh proxyMeshReverser;
	private static Material[] proxyMatsReverser;
	private static Mesh proxyMeshCutout;
	private static Material[] proxyMatsCutout;
		// --- Рация: поза удержания берётся у игровой рации (один раз) ---
		private static bool radioProbeDone;
		private static float radioNextProbe;
		private static NonVRRig radioRig;
		private static Vector3 radioAnchorLocal = Vector3.zero;
		private DV.CabControls.LeverBase lever;
		private float nextReverserDiag;
		// Страховка сети: авторитетное состояние доспрашиваем раз в секунду.
		// Пакеты могут потеряться, прийти до создания компонента или до
		// загрузки интерьера — тогда рукоятка так и не появится.
		private float netResyncTimer;
		private Camera cam;
		private bool inside;
		private float portTimer;
		private float safe = 0.5f;
		private bool safeKnown;
		// Последнее «чужое» значение порта, которое мы поймали и сбросили.
		// Без этого HoldPort пишет в лог каждые ~0.1 с, пока рычаг
		// физически удерживают в не-нейтральном положении.
		private float lastHeldRaw = float.NaN;
		private string status = "не инициализировано";
		// CSV локализации мода подгружается один раз на сессию.
		private static bool locIngestTried;
		// Порядковый номер компонента: в мире две секции ТЭ-3 (по рукоятке
		// на секцию), их логи неразличимы без метки. Номер дописывается к
		// logTag в Start — все строки [РУЧ]/[ОТСЕЧКА] становятся
		// уникальными в пределах сессии.
		private static int instanceCount;
		private int instanceNo;
		private float hintUntil = -1f;
		// До какого времени показывать «рукоятка вынута в другой секции».
		private float blockedUntil = -1f;
		// Давление в ТМ при последней проверке стопора (абс. шкала ДВ).
		private float lastCutoutPressure = -1f;
		// Текущее состояние стопора: true — зафиксирован, false — Released.
		private bool cutoutStopperLocked;
		// Последнее логируемое состояние стопора, чтобы не спамить лог.
		private bool cutoutStopperLogged;
		// Следующая попытка докачать меш в чужой кабине (для прокси).
		private float discoverRetry;
		// До какого времени показывать «поставьте реверсор в нейтраль».
		private float neutralDenyUntil = -1f;
		private bool aiming;
		// Рукоятку реверсора вынимаем из гнезда только в нейтральном
		// положении — как на настоящем ТЭ-3 (механическая блокировка).
		// Отсечки (367) не касается: у неё нейтрали нет.
		// Допуск 0,05 по порту 0..1: нейтраль 0,5, рычаг встаёт в отсечки
		// точно. Порт неизвестен (sim ещё не собран) — не запираем игрока
		// без рукоятки, разрешаем.
		private const float NeutralTolerance = 0.05f;
		// Порог давления в ТМ (абс. шкала ДВ, 1.0 = атмосфера), ниже которого
		// стопорный замок выпускает вал и рукоятку 367 можно извлечь.
		// По инструкции: 0,03 МПа ≈ 0,3 кгс/см² избыточного = 1,3 бар абсолютно.
		private const float CutoutRemovalPressureThreshold = 1.3f;
		// Если порт рычага не найдён, нейтраль НЕ считается достигнутой:
		// раньше возврат true молча разрешал снять рукоятку в любом положении
		//при ненайденном порте. Теперь запрет (безопасное поведение).
		private bool ReverserInNeutral()
		{
			if (kind != Kind.Reverser)
			{
				return true;
			}
			if (!safeKnown)
			{
				ReadSafe();
			}
			FastPort port = LeverPort();
			if (port == null)
			{
				if (!leverPortMissLogged)
				{
					leverPortMissLogged = true;
					TE3Log.Write(logTag, "порт рычага реверсора не найден: снятие рукоятки запрещено, пока порт не появится");
				}
				return false;
			}
			return Mathf.Abs(port.Get() - safe) < NeutralTolerance;
		}
		// Порт рычага с перебором кандидатов: в префабах имя порта
		//реверсора встречается в разных записях (см. Te3ReverserShaft).
		private static readonly string[] ReverserPortCandidates =
		{
			"reverser.CONTROL_EXT_IN", "reverser.Control_EXT_IN",
			"ext_reverser.EXT_IN", "reverser.EXT_IN"
		};
		private FastPort leverPort;
		private bool leverPortSearched;
		private bool leverPortMissLogged;
		private FastPort LeverPort()
		{
			if (leverPortSearched)
			{
				return leverPort;
			}
			leverPortSearched = true;
			if (car == null)
			{
				return null;
			}
			if (kind == Kind.Reverser)
			{
				for (int i = 0; i < ReverserPortCandidates.Length; i++)
				{
					FastPort found;
					if (SimPortReader.TryGet(car, ReverserPortCandidates[i], out found)
						&& found != null)
					{
						leverPort = found;
						TE3Log.Write(logTag, "порт рычага: " + ReverserPortCandidates[i]);
						break;
					}
				}
			}
			else if (!SimPortReader.TryGet(car, portId, out leverPort) || leverPort == null)
			{
				leverPort = null;
			}
			return leverPort;
		}
		// Запрет снятия с объяснением. Возвращает true, если снятие
		// запрещено (звать перед каждым путём Installed -> наружу).
		private bool DenyRemovalIfNotNeutral()
		{
			if (kind == Kind.BrakeCutout)
			{
				// Рукоятку 367 можно вынуть только после полной разрядки ТМ:
				// стопорный замок выпускает вал только при давлении ниже
				// ~0,03 МПа (≈1,3 бар абсолютно на шкале ДВ).
				if (IsCutoutRemovalLocked())
				{
					neutralDenyUntil = Time.time + 3f;
					TE3Log.Write(logTag, "снятие 367 заблокировано: стопорный замок удерживает вал —"
						+ " сначала затормозите с полной разрядкой магистрали");
					return true;
				}
				return false;
			}
			if (ReverserInNeutral())
			{
				return false;
			}
			neutralDenyUntil = Time.time + 3f;
			TE3Log.Write(logTag, "снятие заблокировано: реверсор не в нейтрали —"
				+ " вынуть рукоятку можно только в нейтральном положении");
			return true;
		}

		public bool CanRemoveInSimulation()
		{
			if (kind == Kind.Reverser)
				return ReverserInNeutral();
			return car != null && car.brakeSystem != null
				&& car.brakeSystem.brakePipePressure < CutoutRemovalPressureThreshold;
		}

		private bool IsCutoutRemovalLocked()
		{
			return Te3Net.IsAuthority ? !CanRemoveInSimulation() : cutoutStopperLocked;
		}
		// Стопорный замок блока 367: давление в ТМ держит вал в гнезде.
		// Переход Installed_Locked <-> Installed_Unlocked в зависимости от
		// текущего давления в тормозной магистрали этой секции.
		private void UpdateCutoutStopper()
		{
			if (kind != Kind.BrakeCutout || !Te3Net.IsAuthority)
			{
				return;
			}
			if (state != HandleState.Installed_Locked && state != HandleState.Installed_Unlocked)
			{
				return;
			}
			if (car == null || car.brakeSystem == null)
			{
				return;
			}
			float pressure = car.brakeSystem.brakePipePressure;
			// Если давление упало ниже порога — стопор释放, вал можно поворачивать.
			bool lockedNow = pressure >= CutoutRemovalPressureThreshold;
			cutoutStopperLocked = lockedNow;
			HandleState nextState = lockedNow ? HandleState.Installed_Locked : HandleState.Installed_Unlocked;
			if (state != nextState)
			{
				state = nextState;
				lastLocalState = state;
				Apply();
				Te3Net.HandleAdapter?.OnLocalHandleChanged(this);
				TE3Log.Write(logTag, "стопор 367: давление ТМ=" + pressure.ToString("F2")
					+ " бар -> состояние=" + StateName()
					+ (lockedNow ? " (фиксировано давлением)" : " (освобождён, можно извлечь)"));
				cutoutStopperLogged = lockedNow;
			}
			else if (!cutoutStopperLogged && !lockedNow)
			{
				cutoutStopperLogged = true;
			}
			lastCutoutPressure = pressure;
		}
		private void Start()
		{
			Configure();
			instanceNo = ++instanceCount;
			logTag = logTag + "#" + instanceNo;
			vrMode = VRManager.IsVREnabled();
			car = GetComponent<TrainCar>();
			if (car != null && !interiorHooked)
			{
				car.InteriorLoaded += OnInteriorLoaded;
				interiorHooked = true;
			}
			ReadSafe();
			Discover();
			Apply();
			ApplyAuthoritativeIfAny();
			lastLocalState = state;
			TE3Log.Write(logTag, "старт: состояние=" + state + ", " + status);
		}
		// Все различия между рычагами — здесь.
		private void Configure()
		{
			if (kind == Kind.BrakeCutout)
			{
				// Имя рычага отсечки в кабине — C_Cutcout, с двумя «т».
				leverRootName = "C_Cutcout";
				// Отдельного гнезда у отсечки нет: сам рычаг и есть посадочное
				// место, меш kran367 лежит прямо на C_Cutcout.
				socketName = null;
				handleName = "kran367";
				portId = "brakeCutout.EXT_IN";
				logTag = "ОТСЕЧКА";
				titleEn = "Brake cutout handle";
				safe = 0f;
				safeKnown = true;
			}
			else
			{
				leverRootName = "C_Revers";
				socketName = "reverser_handle";
				handleName = "reverser_rukoyatka";
				portId = "reverser.CONTROL_EXT_IN";
				logTag = "РУЧ";
				titleEn = "Reverser handle";
			}
		}
		private void OnDestroy()
		{
			if (car != null && interiorHooked)
			{
				car.InteriorLoaded -= OnInteriorLoaded;
				interiorHooked = false;
			}
			// VRTK-объекты живут на мешах кабины и клоне инвентаря — обычно
			// умирают вместе с нами, но клон может пережить вагон. Снимаем
			// подписки явно, иначе уничтоженная рукоятка висит на живых
			// событиях инвентаря.
			try
			{
				if (vrGrab != null)
				{
					vrGrab.InteractableObjectTouched -= OnVrTouched;
					vrGrab.InteractableObjectGrabbed -= OnVrGrabbed;
					vrGrab.InteractableObjectUngrabbed -= OnVrUngrabbed;
					vrGrab.InteractableObjectUsed -= OnVrUsed;
				}
			}
			catch (Exception)
			{
			}
			try
			{
				if (cloneGrab != null && !ReferenceEquals(cloneGrab, vrGrab))
				{
					cloneGrab.InteractableObjectGrabbed -= OnVrGrabbed;
					cloneGrab.InteractableObjectUngrabbed -= OnVrUngrabbed;
					cloneGrab.InteractableObjectUsed -= OnVrUsed;
				}
			}
			catch (Exception)
			{
			}
			ParkPersonalClone();
			SimPortReader.Forget(car);
			DestroyRemoteProxy();
			if (vrMode)
				RetireMountedVrHandle(restoreToSocket: true);
			else
				Release();
		}
		private void OnInteriorLoaded(GameObject loaded)
		{
			if (vrMode && loaded != null && loaded == interior && discovered)
				return;
			if (vrMode)
			{
				bool stowMounted = state == HandleState.Carried && !cloneInHand && !netRemoteCarried;
				RetireMountedVrHandle(restoreToSocket: false);
				if (stowMounted)
					StowToInventory("VR: меш кабины выгружен, личная рукоятка возвращена в инвентарь");
			}
			else
				Release();
			interior = loaded;
			discovered = false;
			socket = null;
			handle = null;
			lever = null;
			// События личного предмета переживают смену интерьера.
			SimPortReader.Forget(car);
			DestroyRemoteProxy();
			Discover();
			Apply();
			ApplyAuthoritativeIfAny();
			TE3Log.Write(logTag, "интерьер перезагружен: " + status);
		}

		private void RetireMountedVrHandle(bool restoreToSocket)
		{
			var grab = vrGrab;
			vrGrab = null;
			if (grab != null)
			{
				grab.InteractableObjectTouched -= OnVrTouched;
				grab.InteractableObjectGrabbed -= OnVrGrabbed;
				grab.InteractableObjectUngrabbed -= OnVrUngrabbed;
				grab.InteractableObjectUsed -= OnVrUsed;
				if (grab.IsGrabbed())
					grab.ForceStopInteracting();
			}
			if (!cloneInHand)
				vrHeld = vrUngrabPending = vrStowPending = false;
			if (handle == null)
				return;
			if (restoreToSocket && installedParent != null)
			{
				Release();
				if (grab != null)
				{
					UnityEngine.Object.Destroy(grab.grabAttachMechanicScript);
					UnityEngine.Object.Destroy(grab);
				}
				var telegrab = handle.GetComponent<MountedHandleTelegrab>();
				if (telegrab != null)
					UnityEngine.Object.Destroy(telegrab);
				return;
			}
			TE3Log.WriteFile(logTag, "VR: очистка старого меша " + DescribeVrObject(handle.gameObject));
			if (interior == null || !handle.IsChildOf(interior.transform))
				UnityEngine.Object.Destroy(handle.gameObject);
			handle.gameObject.SetActive(false);
		}
		// Нейтраль реверсора берём у самой игры, а не задаём числом:
		// у ReverserControl.NEUTRAL_VALUE своё значение.
		private void ReadSafe()
		{
			if (safeKnown || kind != Kind.Reverser)
			{
				return;
			}
			try
			{
				FieldInfo field = typeof(DV.Simulation.Controllers.ReverserControl)
					.GetField("NEUTRAL_VALUE", BindingFlags.Static | BindingFlags.Public);
				if (field != null)
				{
					safe = Convert.ToSingle(field.GetValue(null));
					safeKnown = true;
					TE3Log.Write(logTag, "нейтраль реверсора=" + safe.ToString("F3"));
				}
			}
			catch (Exception ex)
			{
				TE3Log.Write(logTag, "не удалось прочитать нейтраль, беру 0.5: " + ex.Message);
			}
		}
		private void Discover()
		{
			if (discovered)
			{
				return;
			}
			// Ссылки на интерьер могут протухнуть между кадрами: обход в try.
			try
			{
			// Меш из прошлого интерьера держится на камере и никогда сам
			// не вернётся: смена интерьера создаёт новые объекты, и старая
			// рукоятка осталась бы висеть в воздухе второй копией.
			Release();
			if (interior == null && car != null)
			{
				interior = car.loadedInterior;
			}
			if (interior == null)
			{
				status = "кабина не загружена";
				return;
			}
			Transform[] all = interior.GetComponentsInChildren<Transform>(true);
			Transform leverRoot = null;
			foreach (Transform t in all)
			{
				if (t != null && t.name == leverRootName)
				{
					leverRoot = t;
					break;
				}
			}
			if (leverRoot == null)
			{
				status = "не найден " + leverRootName;
				return;
			}
			foreach (Transform child in leverRoot)
			{
				if (child.name == handleName)
				{
					handle = child;
				}
				else if (socketName != null && child.name == socketName)
				{
					socket = child;
				}
			}
			if (handle == null)
			{
				status = "не найден " + handleName;
				return;
			}
			// Гнездо нужно для точки установки. У отсечки его нет, там
			// посадочное место — сам рычаг.
			if (socket == null)
			{
				socket = leverRoot;
			}
			DV.CabControls.LeverBase[] levers =
				interior.GetComponentsInChildren<DV.CabControls.LeverBase>(true);
			foreach (DV.CabControls.LeverBase candidate in levers)
			{
				if (candidate != null && candidate.transform == leverRoot)
				{
					lever = candidate;
					break;
				}
			}
			// Позу снимаем до того, как что-то переродим.
			installedParent = handle.parent;
			installedLocalPos = handle.localPosition;
			installedLocalRot = handle.localRotation;
			installedLocalScale = handle.localScale;
			installedLayer = handle.gameObject.layer;
			discovered = true;
			// Рукоятка найдена в кабине, но НЕ авто-устанавливаем: состояние
			// остаётся Stored (рукоятка в инвентаре/не вставлена), пока игрок
			// сам не вставит её в гнездо. Раньше здесь былフォрсированный
			// переход Stored -> Installed, из-за чего при спавне обеих секций
			// все четыре рукоятки сразу оказывались «вставленными» — и поезд
			// не ехал, потому что лидирующая секция определялась некорректно.
			// Ведущая секция определяется по вставленной рукоятке блокировки
			// (367): см. Te3LoadLampSystem (car1 по CutoutHandleInstalled).
			status = "найдено: рычаг=" + leverRootName
			+ ", гнездо=" + (socket == leverRoot ? leverRootName : socketName)
			+ ", рукоятка=" + handleName
			+ ", порт=" + portId
			+ ", исходный слой=" + LayerMask.LayerToName(installedLayer);
		// Меш для чужого прокси запоминаем сразу: потом кабины может не
		// быть, а рукоятку в руках у другого игрока показать надо.
		CacheProxyAssets();
			if (vrMode)
			{
				SetupVrGrab();
				SetupClone();
			}
			}
			catch (MissingReferenceException)
			{
				// Интерьер ушел под нами: ждём перезагрузку кабины.
				discovered = false;
				socket = null;
				handle = null;
				lever = null;
				interior = car != null ? car.loadedInterior : null;
				status = "интерьер пересоздан, ждём загрузку";
			}
		}
		private void Update()
		{
			if (car == null)
			{
				return;
			}
			// Страховка от «залипшего» удержания: если объект
			// уничтожен в руке, события Ungrab не придёт, и ввод
			// (клавиатура + додержание у камеры) залипнет навсегда.
			if (vrHeld)
			{
				if (vrHeldSince < 0f)
				{
					vrHeldSince = Time.time;
				}
				else if (Time.time - vrHeldSince > 2f)
				{
					bool stillHeld = false;
					try
					{
						stillHeld = (vrGrab != null && vrGrab.IsGrabbed())
							|| (cloneGrab != null && cloneGrab.IsGrabbed());
					}
					catch (Exception)
					{
						stillHeld = false;
					}
					if (stillHeld)
					{
						vrHeldSince = Time.time;
					}
					else
					{
						vrHeld = false;
						vrHeldSince = -1f;
						TE3Log.Write(logTag, "VR: удержание сброшено по таймауту — событие Ungrab потерялось");
						if (state == HandleState.Carried && !netRemoteCarried && !VrTransferPending)
							StowToInventory("VR: контакт с контроллером потерян, рукоятка возвращена в инвентарь");
					}
				}
			}
			else
			{
				vrHeldSince = -1f;
			}
		// Интерьер выгрузился (смена сцены, деспаун вагона), а меш
		// в руках отцеплён от кабины: без реакции он останется в мире
		// сиротой. Держим его у корня своей секции: при перезагрузке
		// кабины Discover перепривяжет меш.
		if (state == HandleState.Carried && !vrHeld && car.loadedInterior == null)
		{
			KeepCarriedHandleWithCar();
		}
		bool active = car == PlayerManager.Car;
		if (!active)
		{
			inside = false;
			// В чужой кабине меш тоже нужен: без него Apply не спрячет
			// рукоятку, взятую другим игроком, и не построится прокси.
			// Интерьер соседней секции обычно загружен (стоит рядом) —
			// докачиваем по таймеру, а не каждый кадр.
			if (!discovered && Time.time >= discoverRetry)
			{
				discoverRetry = Time.time + 2f;
				if (car.loadedInterior != null)
				{
					Discover();
					Apply();
					ApplyAuthoritativeIfAny();
				}
			}
		}
			else
			{
				cam = PlayerManager.ActiveCamera;
				if (discovered && state == HandleState.Stored && personalVrHandles[(int)kind] == null)
					SetupClone();
				if (!inside)
				{
					inside = true;
					hintUntil = Time.time + HintSeconds;
					TE3Log.Write(logTag, "вошёл в кабину: " + StateName());
				}
				// Discover обходит весь интерьер кабины: пока меш не найден,
				// делаем это по таймеру, а не каждый кадр.
				if (!discovered && Time.time >= discoverRetry)
				{
					discoverRetry = Time.time + 1f;
					Discover();
					Apply();
				}
				ProbeRadio();
				if (state == HandleState.Carried && cam != null && !vrHeld
					&& !cloneInHand && !netRemoteCarried)
				{
					FollowCamera();
				}
				Interact();
				TrackAim();
				RefreshInstalledPose();
				ReverserDiagnostics();
			}
			// Удержание порта в безопасном значении — ВСЕГДА, где у секции
			// вынута рукоятка: на соседней секции рычаг без этого
			// остаётся подвижным, и тягу можно дать без рукоятки.
			HoldPort();
			UpdateCutoutStopper();
			// Авторитетное состояние рукояток доспрашиваем всегда в MP:
			// пропущенный пакет или кабина, загрузившаяся позже события,
			// иначе оставят чужую рукоятку невидимой.
			if (Te3Net.MultiplayerActive && Te3Net.HandleAdapter != null)
			{
				netResyncTimer += Time.deltaTime;
				if (netResyncTimer >= 1f)
				{
					netResyncTimer = 0f;
					ApplyAuthoritativeIfAny();
				}
			}
			// Разбор VR-событий идёт ВСЕГДА, а не только когда игрок стоит
			// в своём вагоне: инвентарь один на весь поезд — клон этой секции
			// спокойно достают из слота, пока игрок ходит по другим кабинам.
			// Раньше Update выходил по проверке car == PlayerManager.Car,
			// отпускание контроллера не обрабатывалось, и рукоятка просто
			// падала на пол без единой строки в логе.
			ProcessVrPending();
			if (vrMode && !hidePersonalClone && state == HandleState.Stored && cloneGo != null
				&& Time.time >= cloneNextRegisterTry)
			{
				RegisterCloneInInventory();
			}
			// Прокси "в руках у другого игрока" виден всем, независимо от
			// того, в какой кабине стоит локальный игрок.
			UpdateRemoteProxy();
		}

		private void LateUpdate()
		{
			if (!vrMode || cloneGo == null || Time.frameCount <= cloneCheckAfterFrame
				|| Time.unscaledTime < nextCloneCheck)
				return;
			nextCloneCheck = Time.unscaledTime + 0.25f;
			if (hidePersonalClone)
			{
				if (cloneGo.activeSelf)
					HidePersonalClone();
				return;
			}
			if (cloneGo.activeSelf && !cloneInHand)
			{
				TE3Log.WriteFile(logTag, "VR: личный предмет обнаружен вне слота " + DescribeVrObject(cloneGo));
				PutCloneToInventory();
			}
		}

		private static string DescribeVrObject(GameObject item)
		{
			if (item == null)
				return "-";
			var parent = item.transform.parent;
			var inventory = SingletonBehaviour<Inventory>.Instance;
			return $"{item.name}#{item.GetInstanceID()} parent={(parent != null ? parent.name : "world")}"
				+ $" active={item.activeSelf} inInventory={inventory != null && inventory.Contains(item)}"
				+ $" equipped={(inventory != null ? inventory.GetEquipSlotForItem(item) : -1)}";
		}
		// Можно ли локально менять рукоятку: стоим в её кабине, её не держит
		// другой игрок по сети, и в MP мы владелец кабины (иначе два игрока
		// в одной кабине дерутся за один EXT_IN — отсюда "самопроизвольные"
		// срабатывания).
		private bool CanInputHere()
		{
			if (car == null || car != PlayerManager.Car)
			{
				return false;
			}
			if (netRemoteCarried)
			{
				return false;
			}
			return Te3Net.IsCabInputAllowed(car);
		}
		// Наведение считаем всегда по гнезду: это и есть область установки.
		// У отсечки гнезда нет, там гнездом считается сам рычаг.
		private void TrackAim()
		{
			aiming = false;
			if (cam == null || socket == null)
			{
				return;
			}
			aiming = AimedAt(socket, RemoveDistance);
		}
		// Удерживаем безопасное значение порта, пока рукоятка снята. Иначе
		// рычаг остаётся в крайнем положении и тянет локомотив без рукоятки
		// в гнезде.
		//
		// ПРАВИЛО ТОЛЬКО В СВОЕЙ КАБИНЕ. Пока удержание выполнялось на всех
		// секциях сразу, вторая (незанятая) кабина держала реверсор в
		// нейтрали, а штатная MU-цепь приносила этот нейтраль обратно в
		// кабину машиниста — рукоятка отскакивала в нейтраль при любой
		// попытке перевода (проверено 04.12.2026: порт реверсора скакал
		// 0.50 ↔ 1.00 с периодом 4 кадра, grabbed=True). Порт реверсора
		// команды ведущей кабины применяются внутри расчёта тяги.
		private void HoldPort()
		{
			// Клиент не пишет порты: безопасное значение реверсора держит
			// хост, а к нам оно приходит по сети.
			if (!Te3Net.IsAuthority)
			{
				return;
			}
			// Удержание — только в кабине, где сидит машинист. В чужой
			// кабине свой удержатель нейтрали ломает управление ведущей.
			if (Te3Net.MultiplayerActive ? !Te3Net.TryGetCabOwner(car, out _) : car != PlayerManager.Car)
			{
				return;
			}
			if (Installed)
			{
				// Стопор ограничивает извлечение 367. Вставленный рычаг
				// должен открывать магистраль и при атмосферном давлении.
				return;
			}
			portTimer += Time.deltaTime;
			if (portTimer < PortPollInterval)
			{
				return;
			}
			portTimer = 0f;
			FastPort port;
			if (!SimPortReader.TryGet(car, portId, out port))
			{
				return;
			}
			float value = port.Get();
			if (Mathf.Abs(value - safe) < 0.001f)
			{
				lastHeldRaw = float.NaN;
				return;
			}
			port.Set(safe);
			// Рычаг удерживают извне каждые ~0.1 с — пишем в лог только
			// когда пойманное значение реально изменилось, иначе одна
			// удерживаемая тяга даёт десятки строк.
			if (value != lastHeldRaw)
			{
				lastHeldRaw = value;
				TE3Log.Write(logTag, "рычаг без рукоятки: порт " + portId
					+ " " + value.ToString("F2") + " -> " + safe.ToString("F2"));
			}
		}
		// Рукоятка отсечки (367) физически одна на ТЭ-3: вставлена (или в
		// руках) она может быть только в одной секции. Если в другой секции
		// состава она уже вынута — новую в руки не отдаём, иначе можно
		// случайно вставить обе и «управлять пневматикой из двух кабин».
		// Реверсора это не касается: у реверсора рукоятка у каждой кабины
		// своя, развязана с отсечкой.
		private bool CutoutTakenElsewhere()
		{
			if (kind != Kind.BrakeCutout || Te3Net.MultiplayerActive)
				return false;

			DetachableHandle otherHandle = FindActiveCutoutInOtherSection(car);
			if (otherHandle == null)
				return false;

			blockedUntil = Time.time + 3f;
			TE3Log.Write(logTag, "взятие рукоятки заблокировано: она занята в секции "
				+ Te3Sections.Name(otherHandle.car) + " (" + otherHandle.StateName() + ")");
			return true;
		}

		public static DetachableHandle FindActiveCutoutInOtherSection(TrainCar car, TrainCar source = null)
		{
			foreach (TrainCar other in Te3Sections.Group(car))
			{
				if (other == car || other == source)
					continue;
				DetachableHandle otherHandle = Find(other, Kind.BrakeCutout);
				if (otherHandle != null && otherHandle.NetState != HandleState.Stored)
					return otherHandle;
			}
			return null;
		}

		internal bool UsesInteractionKey(KeyCode key)
		{
			var action = ActionKeys();
			var stow = StowKeys();
			return key == action[Mathf.Clamp(ActionIndex(), 0, action.Length - 1)]
				|| key == stow[Mathf.Clamp(StowIndex(), 0, stow.Length - 1)];
		}
		private void Interact()
		{
			// Рукоятку держит другой игрок — локально ей управлять нельзя.
			if (netRemoteCarried)
			{
				return;
			}
			bool canManage = Te3Net.CanHandleLocomotive(car, kind);
			bool canStowOwn = state == HandleState.Carried && netOwner == Te3Net.LocalPlayerId;
			if (!canManage && !canStowOwn)
			{
				return;
			}
			// Пока рукоятку держит контроллер, клавиши ей не указывают.
			if (cam == null || vrHeld)
			{
				return;
			}
			// Клавиша «убрать»: в VR убираем в настоящий инвентарь, в обычной
			// игре — по-старому переключаем между руками и гнездом.
			if (Pressed(StowKeys(), StowIndex()))
			{
				if (vrMode)
				{
					if (state != HandleState.Stored)
					{
						// Из гнезда в инвентарь — тоже снятие: реверсор
						// только в нейтрали. В руках — можно всегда.
						if (Installed && DenyRemovalIfNotNeutral())
						{
							return;
						}
						StowToInventory("VR: убрана в инвентарь клавишей");
					}
					return;
				}
				Stow();
				return;
			}
			if (!canManage)
				return;
			Transform target = socket;
			if (target == null)
			{
				return;
			}
			float reach = state == HandleState.Carried ? InstallDistance : RemoveDistance;
			if (!AimedAt(target, reach))
			{
				return;
			}
			if (!Pressed(ActionKeys(), ActionIndex()))
			{
				return;
			}
			// В VR со слота достаём через штатный equip: инвентарь сам
			// подхватит клон контроллером, наше событие выставит Carried.
			if (vrMode && state == HandleState.Stored)
			{
				TakeFromInventory();
				return;
			}
			if (state == HandleState.Carried)
			{
				state = HandleState.Installed_Locked;
				// Страховка: если клон где-то ещё остался в инвентаре.
				RemoveCloneFromInventory();
				if (cloneGo != null)
				{
					cloneGo.SetActive(false);
				}
				cloneInHand = false;
			}
			else
			{
				// Снятие из гнезда: реверсор — только в нейтрали.
				if (DenyRemovalIfNotNeutral())
				{
					return;
				}
				if (CutoutTakenElsewhere())
				{
					return;
				}
				state = HandleState.Carried;
			}
			Apply();
			Report("состояние=" + StateName() + "; " + Where());
		}
		private void TakeFromInventory()
		{
			Inventory inventory = SingletonBehaviour<Inventory>.Instance;
			if (cloneGo != null && inventory != null && inventory.Contains(cloneGo))
			{
				int slot = inventory.EquipItem(cloneGo, 0);
				if (slot >= 0)
				{
					Report("VR: рукоятка достаётся из инвентаря (слот " + slot + ")");
					return;
				}
			}
			// Клона в инвентаре нет — старый путь: меш в руки у камеры.
			state = HandleState.Carried;
			Apply();
			Report("состояние=" + StateName() + "; " + Where());
		}
		// Куда в итоге встал меш: без этого по логу не видно, что именно
		// сдвинулось при установке.
		private string Where()
		{
			if (handle == null)
			{
				return "меш не найден";
			}
			return "меш " + handle.name
				+ " родитель=" + (handle.parent == null ? "НЕТ" : handle.parent.name)
				+ " активен=" + handle.gameObject.activeSelf
				+ " локально=" + Vec(handle.localPosition) + "/" + handle.localEulerAngles
				+ " масштаб=" + Vec(handle.localScale)
				+ " мир=" + Vec(handle.position);
		}
		private static string Vec(Vector3 v)
		{
			return v.x.ToString("F2") + "/" + v.y.ToString("F2") + "/" + v.z.ToString("F2");
		}
		// Убрать в инвентарь: меш просто выключается, состояние запоминается
		// на компоненте. Из гнезда тоже можно — это и есть «снял и убрал»,
		// поэтому из гнезда реверсор уходит тоже только в нейтрали.
		private void Stow()
		{
			if (state == HandleState.Stored)
			{
				if (CutoutTakenElsewhere())
				{
					return;
				}
				state = HandleState.Carried;
			}
			else
			{
				if (Installed && DenyRemovalIfNotNeutral())
				{
					return;
				}
				state = HandleState.Stored;
			}
			Apply();
			Report("состояние=" + StateName() + "; " + Where());
		}
		// ------------------------------------------------------------------
		// VR: хват контроллером. Ставим VRTK-компоненты прямо на меш рукоятки
		// (та же схема, что у ванильных LeverVRTK): захват от коллизии решает
		// GetComponentInParent, поэтому коллизия рукоятки достаётся её
		// собственному интерактиблу, а не рычагу — круть реверсора при этом
		// продолжает работать от остальных коллизий рычага.
		// ------------------------------------------------------------------
		private void SetupVrGrab()
		{
			if (vrGrab != null || handle == null)
			{
				return;
			}
			// Без коллайдера VRTK не видит предмет. Если у меша своего нет —
			// ставим бокс по его габаритам.
			if (handle.GetComponentInChildren<Collider>(true) == null)
			{
				Vector3 center;
				Vector3 size;
				if (TryGetMeshBox(handle, out center, out size))
				{
					BoxCollider box = handle.gameObject.AddComponent<BoxCollider>();
					box.center = center;
					box.size = size;
					TE3Log.Write(logTag, "VR: у меша не было коллайдера, добавлен бокс " + Vec(size));
				}
			}
			vrGrab = handle.gameObject.AddComponent<VRTK_InteractableObject_DV>();
			vrGrab.isGrabbable = true;
			// Кнопка реверсора выше (1), чтобы при перекрытии коллизий
			// срабатывала рукоятка, а не рычаг.
			vrGrab.priority = 2;
			vrGrab.pipaExclusiveInteraction = false;
			vrGrab.isUsable = true;
			vrGrab.useOnlyIfGrabbed = true;
			// Кнопка «use» в руках = убрать в инвентарь.
			// Позы меша. HandPose.Generic (-1) здесь нельзя: при каждом
			// кадре удержания VRTK_HandPoseController_DV.UpdateHandCorrection
			// делает poseToAnchor[interactionHandPoses.GrabPose], а якоря
			// для Generic нет (InitializePoseToAnchor его пропускает) —
			// получаем KeyNotFoundException в лог каждый кадр. Меш без
			// ItemVRTK в OnEnterInteractionGrab всегда помечается
			// SetForceGrabbed(true), поэтому GrabPose читается именно из
			// нашего поля, а не из дефолта HandPose.Grab.
			vrGrab.interactionHandPoses = new DV.Interaction.InteractionHandPoses(
				HandPose.PreGrab, HandPose.Grab, HandPose.Grab);
			var attach = handle.gameObject.AddComponent<MountedHandleGrabAttach>();
			attach.Handle = this;
			attach.precisionGrab = true;
			vrGrab.grabAttachMechanicScript = attach;
			vrGrab.InteractableObjectTouched += OnVrTouched;
			vrGrab.InteractableObjectGrabbed += OnVrGrabbed;
			vrGrab.InteractableObjectUngrabbed += OnVrUngrabbed;
			vrGrab.InteractableObjectUsed += OnVrUsed;
			// Телезахват: рукоятку можно схватить указав на неё с расстояния.
			var telegrab = Telegrabbable.MakeTelegrabbable<MountedHandleTelegrab>(handle.gameObject);
			telegrab.Handle = this;
			TE3Log.Write(logTag, "VR: рукоятка сделана хватаемой (VRTK + telegrab)");
		}

		private bool CanStartMountedVrGrab()
		{
			if (!isActiveAndEnabled || state == HandleState.Stored || netRemoteCarried)
				return false;
			if (Te3Net.MultiplayerActive)
			{
				bool carryingOwn = state == HandleState.Carried && netOwner == Te3Net.LocalPlayerId;
				if (!carryingOwn && (PlayerManager.Car != car || !Te3Net.CanHandleLocomotive(car, kind)
					|| (netOwner != Te3Net.NoPlayer && netOwner != Te3Net.LocalPlayerId)))
					return false;
			}
			if (!Installed)
				return true;
			return kind == Kind.BrakeCutout ? !IsCutoutRemovalLocked() : ReverserInNeutral();
		}

		private sealed class MountedHandleGrabAttach : VRTK_ChildOfControllerGrabAttach
		{
			public DetachableHandle Handle;

			public override bool ValidGrab(Rigidbody attachPoint)
			{
				return Handle != null && Handle.CanStartMountedVrGrab() && base.ValidGrab(attachPoint);
			}

			public override bool StartGrab(GameObject controller, GameObject target, Rigidbody attachPoint)
			{
				return ValidGrab(attachPoint) && base.StartGrab(controller, target, attachPoint);
			}
		}

		private sealed class MountedHandleTelegrab : TelegrabbableGrabbable
		{
			public DetachableHandle Handle;

			public override bool IsTelegrabAllowed(Vector3 point)
			{
				return Handle != null && Handle.CanStartMountedVrGrab() && base.IsTelegrabAllowed(point);
			}
		}
		// Габаритный бокс меша в локальных координатах root. Меши берём из
		// MeshFilter (sharedMesh.bounds читается даже у нередактируемых мешей
		// бандла), мировые углы не нужны — для рукоятки 5x16 см достаточно и
		// приближения по масштабу.
		private static bool TryGetMeshBox(Transform root, out Vector3 center, out Vector3 size)
		{
			center = Vector3.zero;
			size = Vector3.zero;
			bool has = false;
			MeshFilter[] filters = root.GetComponentsInChildren<MeshFilter>(true);
			for (int i = 0; i < filters.Length; i++)
			{
				MeshFilter filter = filters[i];
				if (filter == null || filter.sharedMesh == null)
				{
					continue;
				}
				Bounds meshBounds = filter.sharedMesh.bounds;
				Vector3 localCenter;
				Vector3 localSize;
				if (filter.transform == root)
				{
					localCenter = meshBounds.center;
					localSize = meshBounds.size;
				}
				else
				{
					localCenter = root.InverseTransformPoint(
						filter.transform.TransformPoint(meshBounds.center));
					Vector3 from = filter.transform.lossyScale;
					Vector3 to = root.lossyScale;
					localSize = new Vector3(
						to.x > 0.0001f ? meshBounds.size.x * from.x / to.x : meshBounds.size.x,
						to.y > 0.0001f ? meshBounds.size.y * from.y / to.y : meshBounds.size.y,
						to.z > 0.0001f ? meshBounds.size.z * from.z / to.z : meshBounds.size.z);
				}
				if (!has)
				{
					center = localCenter;
					size = localSize;
					has = true;
				}
				else
				{
					Bounds union = new Bounds(center, size);
					union.Encapsulate(new Bounds(localCenter, localSize));
					center = union.center;
					size = union.size;
				}
			}
			if (has)
			{
				size.x = Mathf.Max(0.02f, size.x);
				size.y = Mathf.Max(0.02f, size.y);
				size.z = Mathf.Max(0.02f, size.z);
			}
			return has;
		}
		// Касание происходит раньше захвата — последний шанс свежо снять позу
		// установки, пока меш ещё на рычаге.
		private void OnVrTouched(object sender, InteractableObjectEventArgs e)
		{
			if (Installed)
			{
				CaptureInstalledPose();
			}
		}
		private void OnVrGrabbed(object sender, InteractableObjectEventArgs e)
		{
			bool fromClone = cloneGrab != null && ReferenceEquals(sender, cloneGrab);
			if (!fromClone && !ReferenceEquals(sender, vrGrab))
				return;
			DetachableHandle target = fromClone ? CurrentCarHandle() : this;
			bool canGrabClone = !hidePersonalClone && !(Installed && (!Te3Net.MultiplayerActive || netOwner == Te3Net.LocalPlayerId))
				&& target != null && target.discovered && target.state == HandleState.Stored
				&& Te3Net.CanHandleLocomotive(target.car, kind);
			if (fromClone ? !canGrabClone : !CanStartMountedVrGrab())
			{
				TE3Log.WriteFile(logTag, $"VR: отказ захвата state={state} {DescribeVrObject(fromClone ? cloneGo : handle?.gameObject)}");
				(fromClone ? cloneGrab : vrGrab)?.ForceStopInteracting();
				vrHeld = false;
				vrUngrabPending = false;
				if (!fromClone && Installed)
					Apply();
				if (fromClone)
				{
					if (hidePersonalClone)
						HidePersonalClone();
					else
					{
						cloneNextRegisterTry = 0f;
						cloneCheckAfterFrame = Time.frameCount;
					}
				}
				return;
			}
			if (fromClone && target != this)
			{
				target.TakePersonalClone();
				target.BeginVrGrab(true);
				return;
			}
			BeginVrGrab(fromClone);
		}

		private void BeginVrGrab(bool fromClone)
		{
			// Клон приходит из инвентаря (state Stored), меш — из гнезда.
			// Оба заканчиваются одинаково: рукоятка «в руках».
			if (Installed
				|| (fromClone && state == HandleState.Stored))
			{
				state = HandleState.Carried;
			}
			if (fromClone)
			{
				cloneInHand = true;
			}
			vrHeld = true;
			Report(fromClone
				? "VR: взята из инвентаря (клон в руке)"
				: "VR: схвачена контроллером");
		}
		private void OnVrUngrabbed(object sender, InteractableObjectEventArgs e)
		{
			if (vrHeld && (ReferenceEquals(sender, cloneGrab) || ReferenceEquals(sender, vrGrab)))
				vrUngrabPending = true;
		}
		private void OnVrUsed(object sender, InteractableObjectEventArgs e)
		{
			vrStowPending = true;
		}
		// События VRTK приходят из его Update; решение принимаем в своём,
		// когда VRTK уже докрасил меш и вернул его предыдущему родителю.
		// Измерять надо тот объект, который реально в руках: если взяли клон
		// из инвентаря, меш кабины спрятан в гнезде и его дистанция врёт.
		private void ProcessVrPending()
		{
			if (vrUngrabPending)
			{
				vrUngrabPending = false;
				vrHeld = false;
				if (state != HandleState.Carried)
				{
					// Stored здесь нормален (уборка кнопкой уже прошла и
					// погасила свой Ungrab) — не шумим. Всё остальное по
					// логу раньше не отличить было от «событие потеряно».
					if (state != HandleState.Stored)
					{
						TE3Log.Write(logTag, "VR: отпускание проигнорировано: состояние="
							+ StateName());
					}
				}
				else
				{
					Transform held = HeldTransform();
					Transform targetSocket = InstallSocket();
					float distance = (held != null && targetSocket != null)
						? Vector3.Distance(held.position, targetSocket.position)
						: float.MaxValue;
					if (targetSocket == null)
					{
						// Своя кабина (и своё гнездо) не загружены, а в
						// текущей гнезда нет — держать предмет в руках
						// некуда, возвращаем в инвентарь.
						StowToInventory("VR: гнездо недоступно — убрана в инвентарь");
					}
					else if (distance <= VrInstallDistance)
					{
						InstallFromVr(distance);
					}
					else
					{
						StowToInventory("VR: отпущена в " + distance.ToString("F2")
							+ " м от гнезда — убрана в инвентарь");
					}
				}
			}
			if (vrStowPending)
			{
				vrStowPending = false;
				// ForceStop поднимет событие Ungrab, но состояние уже станет
				// Stored, и разбор его проигнорирует.
				if (cloneGrab != null && cloneGrab.IsGrabbed())
				{
					cloneGrab.ForceStopInteracting();
				}
				if (vrGrab != null && vrGrab.IsGrabbed())
				{
					vrGrab.ForceStopInteracting();
				}
				// ForceStop поднимает Ungrab прямо здесь — этот pending
				// гасим сразу, чтобы его не разобрал следующий вызов и не
				// написал «отпускание проигнорировано» после каждой уборки.
				vrUngrabPending = false;
				vrHeld = false;
				if (state != HandleState.Stored)
				{
					// Кнопка use при рукоятке в гнезде — тоже снятие.
					if (Installed && DenyRemovalIfNotNeutral())
					{
						return;
					}
					StowToInventory("VR: убрана в инвентарь кнопкой");
				}
			}
		}
		// Гнездо установки. Пока игрок в своём вагоне — своё (как раньше).
		// Если он ушёл в другую секцию, своё гнездо вместе с интерьером
		// выгружено (ссылка протухла) — целевым становится гнездо той
		// кабины, в которой игрок сейчас стоит.
		private Transform InstallSocket()
		{
			if (car == PlayerManager.Car && discovered)
			{
				return socket;
			}
			DetachableHandle current = CurrentCarHandle();
			if (current != null && current != this && current.discovered)
			{
				return current.socket;
			}
			return null;
		}
		private DetachableHandle CurrentCarHandle()
		{
			return PlayerManager.Car != null ? Find(PlayerManager.Car, kind) : null;
		}
		private Transform HeldTransform()
		{
			if (cloneInHand && cloneGo != null)
			{
				return cloneGo.transform;
			}
			return handle;
		}
		// Убрать в инвентарь: меш кабины возвращается в гнездо и гасится
		// (как и раньше), а в инвентарь ложится клон — штатный слот с
		// иконкой и именем, оттуда его и достают.
		private void StowToInventory(string report)
		{
			state = HandleState.Stored;
			cloneInHand = false;
			Apply();
			PutCloneToInventory();
			Report(report);
		}
		// Установка в гнездо: клон из инвентаря убирается начисто, а роль
		// рукоятки снова принимает меш кабины.
		//
		// Если игрок стоит в ДРУГОЙ секции (своя кабина выгружена, своё
		// гнездо недоступно), целевой меш принадлежит компоненту текущего
		// вагона — установку выполняет он. Токены при этом перепривязываем:
		// наша оболочка (отпущенный клон) становится «рукояткой в его
		// гнезде», а его токен из инвентаря переходит нам как запасной —
		// суммарное число рукояток (гнёзда + слоты) остаётся равным двум.
		private void InstallFromVr(float distance)
		{
			bool cross = !(car == PlayerManager.Car && discovered);
			DetachableHandle target = cross ? CurrentCarHandle() : this;
			if (cross && (target == null || target == this || !target.discovered
				|| target.state != HandleState.Stored || !cloneInHand
				|| cloneGo == null))
			{
				// Гнездо чужой кабины не найдено, занято или у нас не того
				// предмета в руках — ставить некуда, убираем в инвентарь.
				StowToInventory("VR: гнездо в другой кабине недоступно —"
					+ " убрана в инвентарь");
				return;
			}
			if (CutoutTakenElsewhere())
			{
				// Рукоятка уже вынута в другой секции: второй вставлять
				// нельзя, пока оттуда не убрали.
				StowToInventory("VR: рукоятка вынута в другой секции —"
					+ " сначала уберите её оттуда");
				return;
			}
			if (cross && Te3Net.MultiplayerActive)
			{
				if (Te3Net.HandleAdapter?.TryTransferHandle(this, target.car) != true)
					StowToInventory("VR: перенос рукоятки недоступен, она убрана в инвентарь");
				else if (Te3Net.IsClient)
				{
					VrTransferPending = true;
					HidePersonalClone();
				}
				return;
			}
			HidePersonalClone();
			cloneInHand = false;
			if (!cross)
			{
				state = HandleState.Installed_Locked;
				Apply();
				Report("VR: установлена в гнездо (дистанция "
					+ distance.ToString("F2") + " м)");
				return;
			}
			target.TakePersonalClone();
			target.HidePersonalClone();
			target.state = HandleState.Installed_Locked;
			target.Apply();
			state = HandleState.Stored;
			Apply();
			target.Report("VR: принята рукоятка из другой секции");
			Report("VR: рукоятка отдана в гнездо другой секции");
		}
		// Снять подписки VRTK с текущего клона (объект при этом не трогаем:
		// его либо уничтожат владелец, либо он переходит другой секции).
		private void UnsubscribeCloneGrab()
		{
			if (cloneGrab == null)
			{
				return;
			}
			try
			{
				cloneGrab.InteractableObjectGrabbed -= OnVrGrabbed;
				cloneGrab.InteractableObjectUngrabbed -= OnVrUngrabbed;
				cloneGrab.InteractableObjectUsed -= OnVrUsed;
			}
			catch (Exception)
			{
			}
			cloneGrab = null;
		}
		// Взять готовый объект клона и перевесить на него подписки VRTK.
		// Критично для кросс-секционного обмена клонами: раньше
		// подписки оставались на старом объекте, и события граба уходили
		// в чужой компонент.
		private void AdoptClone(GameObject go)
		{
			UnsubscribeCloneGrab();
			cloneGo = go;
			if (go == null)
			{
				return;
			}
			ItemVRTK itemVr = go.GetComponent<ItemVRTK>();
			if (itemVr == null || itemVr.Interactable == null)
			{
				return;
			}
			cloneGrab = itemVr.Interactable;
			try
			{
				cloneGrab.InteractableObjectGrabbed += OnVrGrabbed;
				cloneGrab.InteractableObjectUngrabbed += OnVrUngrabbed;
				cloneGrab.InteractableObjectUsed += OnVrUsed;
			}
			catch (Exception)
			{
			}
		}
		private void TakePersonalClone()
		{
			var source = personalVrHandles[(int)kind];
			if (source == this || cloneGo != null)
				return;
			GameObject item = source != null ? source.cloneGo : parkedVrHandles[(int)kind];
			if (item == null)
				return;
			if (source != null)
				source.AdoptClone(null);
			parkedVrHandles[(int)kind] = null;
			AdoptClone(item);
			hidePersonalClone = false;
			cloneNextRegisterTry = 0f;
			personalVrHandles[(int)kind] = this;
		}

		private void HidePersonalClone()
		{
			hidePersonalClone = true;
			if (cloneGo == null)
				return;
			RemoveCloneFromInventory();
			cloneGo.SetActive(false);
			cloneCheckAfterFrame = Time.frameCount;
		}

		private void ParkPersonalClone()
		{
			if (!ReferenceEquals(personalVrHandles[(int)kind], this))
				return;
			personalVrHandles[(int)kind] = null;
			var item = cloneGo;
			if (item == null)
				return;
			var grab = cloneGrab;
			UnsubscribeCloneGrab();
			if (grab != null && grab.IsGrabbed())
				grab.ForceStopInteracting();
			HidePersonalClone();
			item.transform.SetParent(null, true);
			if (Main.Settings != null && Te3Net.WantsHandle(kind))
				parkedVrHandles[(int)kind] = item;
			else
				UnityEngine.Object.Destroy(item);
			cloneGo = null;
		}

		internal static void ClearParkedVrHandles()
		{
			for (int i = 0; i < parkedVrHandles.Length; i++)
			{
				if (parkedVrHandles[i] != null)
					UnityEngine.Object.Destroy(parkedVrHandles[i]);
				parkedVrHandles[i] = null;
			}
		}
		private void RemoveCloneFromInventory()
		{
			if (cloneGo == null)
			{
				return;
			}
			Inventory inventory = SingletonBehaviour<Inventory>.Instance;
			if (inventory == null)
			{
				return;
			}
			int equipped = inventory.GetEquipSlotForItem(cloneGo);
			if (equipped >= 0)
			{
				inventory.UnequipItem(false, equipped);
			}
			if (inventory.Contains(cloneGo))
			{
				inventory.PurgeFromInventory(cloneGo);
			}
			cloneNextRegisterTry = 0f;
		}
		private void PutCloneToInventory()
		{
			hidePersonalClone = false;
			if (cloneGo == null)
			{
				TakePersonalClone();
				BuildClone();
				if (cloneGo == null)
				{
					return;
				}
			}
			if (cloneGrab != null && cloneGrab.IsGrabbed())
			{
				cloneGrab.ForceStopInteracting();
			}
			RegisterCloneInInventory(force: true);
		}
		// Кладём клон в слот: AddItemToInventory сам разбирается с тем,
		// что предмет уже «эквиплен» (после вынимания из слота он висит в
		// руке) — там он уходит UnequipItem(addToInventory: true).
		private void RegisterCloneInInventory(bool force = false)
		{
			Inventory inventory = SingletonBehaviour<Inventory>.Instance;
			if (inventory == null || cloneGo == null)
			{
				cloneNextRegisterTry = Time.time + 5f;
				return;
			}
			int equipped = inventory.GetEquipSlotForItem(cloneGo);
			if (equipped < 0 && inventory.Contains(cloneGo))
			{
				cloneGo.SetActive(false);
				cloneNextRegisterTry = float.MaxValue;
				return;
			}
			// Перед добавлением включаем: в таком виде предмет в инвентарь
			// кладёт сама игра (EnsureInInventory делает то же самое),
			// после добавления она сама его погасит и отцепит.
			if (!cloneGo.activeSelf)
			{
				cloneGo.SetActive(true);
			}
			int slot = inventory.AddItemToInventory(cloneGo);
			bool ok = inventory.GetEquipSlotForItem(cloneGo) < 0
				&& inventory.Contains(cloneGo);
			if (ok)
			{
				cloneGo.SetActive(false);
				cloneNextRegisterTry = float.MaxValue;
				TE3Log.Write(logTag, "VR: клон в инвентаре, слот " + slot);
				return;
			}
			cloneNextRegisterTry = Time.time + 5f;
			cloneGo.SetActive(false);
			TE3Log.Write(logTag, "VR: не удалось положить клон в инвентарь"
				+ (force ? " (слот " + slot + ")" : "") + ", повтор через 5 с");
		}
		// ------------------------------------------------------------------
		// Клон для инвентаря. Инвентарь игры не умеет работать с «голым»
		// мешем: AssignInventoryLayer идёт через ItemBase, а вынимание из
		// слота приводит предмет к руке через жёсткий каст в ItemVRTK.
		// Поэтому клон собирается как полноценный предмет: Spec.Item +
		// InventoryItemSpec (иконка и имя копируются у ванильного предмета)
		// + ItemVRTK. Меш кабины при этом инвентарь не трогает вообще.
		// ------------------------------------------------------------------
		private void SetupClone()
		{
			if (!vrMode || cloneGo != null || car != PlayerManager.Car)
			{
				return;
			}
			if (personalVrHandles[(int)kind] == null)
				TakePersonalClone();
			BuildClone();
		}
		private void BuildClone()
		{
			if (cloneGo != null || handle == null || personalVrHandles[(int)kind] != null)
			{
				return;
			}
			string stage = "создание GameObject";
			try
			{
				GameObject go = new GameObject(handle.name + "_item");
				cloneGo = go;
				// Клон собираем НА ВЫКЛЮЧЕННОМ объекте: ControlSpec.Awake
				// сам дёргает ControlsInstantiator.Spawn, который добавляет
				// ItemVRTK — и делать это надо только после того, как все
				// поля спека заданы (иначе GenerateHandPoses валится на
				// null handPosesOverride, а повторный AddComponent ругается
				// на второй ControlImplBase).
				go.SetActive(false);
				go.transform.SetPositionAndRotation(handle.position, handle.rotation);
				// Меш и материалы — с меша кабины (одни и те же ассеты).
				stage = "меш";
				MeshFilter sourceFilter = handle.GetComponentInChildren<MeshFilter>(true);
				MeshRenderer sourceRenderer = handle.GetComponentInChildren<MeshRenderer>(true);
				if (sourceFilter != null && sourceFilter.sharedMesh != null)
				{
					go.AddComponent<MeshFilter>().sharedMesh = sourceFilter.sharedMesh;
				}
				if (sourceRenderer != null)
				{
					MeshRenderer renderer = go.AddComponent<MeshRenderer>();
					renderer.sharedMaterials = sourceRenderer.sharedMaterials;
				}
				Vector3 boxCenter;
				Vector3 boxSize;
				if (TryGetMeshBox(handle, out boxCenter, out boxSize))
				{
					BoxCollider collider = go.AddComponent<BoxCollider>();
					collider.center = boxCenter;
					collider.size = boxSize;
				}
				// Якорь для PipaUtils.AlignItemToControllersPipa при вынимании
				// из слота: ItemVRTK ищет "[anchor]" прямым дочером.
				GameObject anchor = new GameObject("[anchor]");
				anchor.transform.SetParent(go.transform, false);
				stage = "спека Item";
				Item spec = go.AddComponent<Item>();
				spec.handPosesOverride = new InteractionHandPoses(
					HandPose.Generic, HandPose.Generic, HandPose.Generic);
				spec.colliderGameObjects = new GameObject[] { go };
				spec.controllerAttachMethod = ItemControllerAttachMethod.ReparentToController;
				spec.precisionGrab = false;
				spec.rigidbodyMass = 0.4f;
				spec.buoyancy = 0f;
				spec.allowedSnapPointTypes = SnapPointTypes.None;
				spec.itemUseApproach = ItemUseApproach.OneShot;
				spec.interactionPriority = 2;
				spec.pipaExclusiveInteraction = false;
				spec.respawnOnDropThroughFloor = false;
				// Клон не участвует в сейвах. StorageSerializer писал бы в
				// сейв itemPrefabName "te3_*", а загрузчик
				// (StartingItemsController.InstantiateItem) ищет префаб через
				// Resources.Load, не находит и каждую загрузку ругается
				// "Couldn't find item prefab ... skipped". Пропущенный предмет
				// восстанавливается сам: после загрузки интерьера Update-ретрай
				// заново кладёт клон в инвентарь.
				spec.excludeFromStorageSerialization = StorageType.Inventory
					| StorageType.World | StorageType.LostAndFound
					| StorageType.ItemContainers | StorageType.InstalledGadgets;
				stage = "InventoryItemSpec";
				InventoryItemSpec inventorySpec = go.AddComponent<InventoryItemSpec>();
				CopyVanillaSpec(inventorySpec);
				// Колонок мышиного перетаскивания — как у ванильных предметов;
				// GrabberStashingHandler рассчитывает на его наличие при
				// equip-событиях.
				stage = "GrabHandlerItem";
				AGrabHandler.AddGrabHandler<GrabHandlerItem>(go, new GameObject[] { go });
				// Пробуждение: ControlSpec.Awake => Spawn сам добавит
				// ItemVRTK (VR) со всем стеком: VRTK-интерактибл,
				// Telegrabbable, ChildOfController (precisionGrab=false —
				// при вынимании предмет встаёт в руку), ItemReparentingVRTK.
				stage = "активация (Spawn ItemVRTK)";
				go.SetActive(true);
				stage = "поиск ItemVRTK";
				ItemVRTK itemVr = go.GetComponent<ItemVRTK>();
				if (itemVr == null)
				{
					throw new InvalidOperationException(
						"ControlsInstantiator не добавил ItemVRTK");
				}
				cloneGrab = itemVr.Interactable;
				if (cloneGrab == null)
				{
					throw new InvalidOperationException(
						"ItemVRTK.Interactable не создан — Setup не отработал");
				}
				stage = "подписка событий";
				cloneGrab.InteractableObjectGrabbed += OnVrGrabbed;
				cloneGrab.InteractableObjectUngrabbed += OnVrUngrabbed;
				cloneGrab.InteractableObjectUsed += OnVrUsed;
				// Паркуем выключенным: в инвентарь его положит
				// RegisterCloneInInventory (там перед добавлением включает).
				go.SetActive(false);
				personalVrHandles[(int)kind] = this;
				TE3Log.Write(logTag, "VR: собран клон для инвентаря " + go.name);
			}
			catch (Exception ex)
			{
				TE3Log.Write(logTag, "VR: не удалось собрать клон (" + stage + "): " + ex);
				if (cloneGo != null)
				{
					UnityEngine.Object.Destroy(cloneGo);
					cloneGo = null;
					cloneGrab = null;
				}
			}
		}
		// Имя слота — свой ключ локализации (CSV мода подхватывается через
		// LocalizationLoader.IngestLocalization), иконка — картинка самого
		// меша рукоятки, отрендеренная один раз при сборке клона. Ванильный
		// предмет остаётся лишь образцом на случай, если и рендер, и
		// локализация не состоялись: без него слот показывает <NOT SET> и
		// пустую иконку. Имя префаба проставляется отдельно: система
		// сохранений читает его только через приватное поле.
		private void CopyVanillaSpec(InventoryItemSpec target)
		{
			FieldInfo prefabName = typeof(InventoryItemSpec)
				.GetField("itemPrefabName", BindingFlags.Instance | BindingFlags.NonPublic);
			if (prefabName != null)
			{
				prefabName.SetValue(target, kind == Kind.Reverser
					? "te3_reverser_handle"
					: "te3_cutout_handle");
			}
			target.ImmuneToDumpster = true;
			InventoryItemSpec source = FindIconTemplate(target);
			EnsureLocalization();
			string ourKey = kind == Kind.Reverser
				? "item/te3_reverser_handle"
				: "item/te3_cutout_handle";
			if (LocalizationAPI.HasTranslation(ourKey))
			{
				target.localizationKeyName = ourKey;
			}
			else if (source != null)
			{
				target.localizationKeyName = source.localizationKeyName;
			}
			else
			{
				target.localizationKeyName = ourKey;
			}
			Sprite icon = BuildIconSprite();
			if (icon != null)
			{
				target.ItemIconSpriteSimple = icon;
				target.ItemIconSprite = icon;
				target.ItemIconSpriteDropped = icon;
				TE3Log.Write(logTag, "VR: иконка слота отрендерена из меша, ключ="
					+ target.localizationKeyName);
			}
			else if (source != null)
			{
				target.ItemIconSpriteSimple = source.ItemIconSpriteSimple;
				target.ItemIconSprite = source.ItemIconSprite;
				target.ItemIconSpriteDropped = source.ItemIconSpriteDropped;
				TE3Log.Write(logTag, "VR: иконка слота взята у образца "
					+ source.gameObject.name + ", ключ=" + target.localizationKeyName);
			}
			else
			{
				TE3Log.Write(logTag, "VR: образец для слота не найден —"
					+ " имя и иконка будут пустыми");
			}
		}
		// Разовый импорт CSV из папки мода. Вызывается при первой сборке
		// клона (интерьер уже загружен, I2 готов); повторные вызовы
		// подавляются флагом.
		private void EnsureLocalization()
		{
			if (locIngestTried)
			{
				return;
			}
			locIngestTried = true;
			try
			{
				if (Main.mod != null && !string.IsNullOrEmpty(Main.mod.Path))
				{
					LocalizationLoader.IngestLocalization(Main.mod.Path);
				}
			}
			catch (Exception ex)
			{
				TE3Log.Write(logTag, "VR: не удалось загрузить локализацию мода: " + ex.Message);
			}
		}
		// Образец для иконки/имени. Ищем по приоритету имён (лом, ключ,
		// отвёртка...), а не по порядку загрузки: иначе первым попадается
		// что угодно вроде маслёнки. Каталожные префабы тоже подходят —
		// читаем у них только ссылки на спрайты.
		private InventoryItemSpec FindIconTemplate(InventoryItemSpec target)
		{
			InventoryItemSpec[] all = Resources.FindObjectsOfTypeAll<InventoryItemSpec>();
			string[] preferred = { "crowbar", "wrench", "screwdriver", "screw", "hammer", "key", "oil" };
			for (int p = 0; p < preferred.Length; p++)
			{
				for (int i = 0; i < all.Length; i++)
				{
					InventoryItemSpec candidate = all[i];
					if (!IsTemplateCandidate(candidate, target))
					{
						continue;
					}
					string goName = candidate.gameObject.name.ToLowerInvariant();
					string locKey = candidate.localizationKeyName != null
						? candidate.localizationKeyName.ToLowerInvariant()
						: "";
					if (goName.Contains(preferred[p]) || locKey.Contains(preferred[p]))
					{
						return candidate;
					}
				}
			}
			// Ничего приоритетного нет — берём первый попавшийся сценный
			// предмет, затем любой загруженный.
			for (int i = 0; i < all.Length; i++)
			{
				if (IsTemplateCandidate(all[i], target) && all[i].gameObject.scene.IsValid())
				{
					return all[i];
				}
			}
			for (int i = 0; i < all.Length; i++)
			{
				if (IsTemplateCandidate(all[i], target))
				{
					return all[i];
				}
			}
			return null;
		}
		private static bool IsTemplateCandidate(InventoryItemSpec candidate, InventoryItemSpec target)
		{
			if (candidate == null || candidate == target)
			{
				return false;
			}
			// Свои же клоны (у них ключ item/te3_*) образцом быть не могут.
			return candidate.localizationKeyName == null
				|| !candidate.localizationKeyName.StartsWith("item/te3_");
		}
		// ------------------------------------------------------------------
		// Иконка слота: рендерим меш рукоятки во временную сцену в пустоте
		// (y=-5000, вокруг ничего нет), двумя направленными светами, в
		// прозрачный RenderTexture — и делаем из кадра Sprite. Если рендер
		// не удался (шейдер, пустой кадр), возвращаем null — вызывающий
		// возьмёт иконку-образец.
		// ------------------------------------------------------------------
		private Sprite BuildIconSprite()
		{
			const int size = 256;
			GameObject root = null;
			GameObject camGo = null;
			GameObject keyLight = null;
			GameObject fillLight = null;
			RenderTexture rt = null;
			try
			{
				if (handle == null)
				{
					return null;
				}
				MeshFilter[] filters = handle.GetComponentsInChildren<MeshFilter>(true);
				root = new GameObject("~te3_icon");
				root.transform.SetPositionAndRotation(handle.position, handle.rotation);
				bool anyMesh = false;
				for (int i = 0; i < filters.Length; i++)
				{
					MeshFilter filter = filters[i];
					if (filter == null || filter.sharedMesh == null)
					{
						continue;
					}
					GameObject part = new GameObject("part");
					part.transform.SetParent(root.transform, false);
					if (filter.transform != handle)
					{
						part.transform.localPosition =
							root.transform.InverseTransformPoint(filter.transform.position);
						part.transform.localRotation =
							Quaternion.Inverse(root.transform.rotation) * filter.transform.rotation;
						part.transform.localScale = filter.transform.lossyScale;
					}
					part.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
					MeshRenderer srcRenderer = filter.GetComponent<MeshRenderer>();
					if (srcRenderer != null)
					{
						MeshRenderer partRenderer = part.AddComponent<MeshRenderer>();
						partRenderer.sharedMaterials = srcRenderer.sharedMaterials;
					}
					anyMesh = true;
				}
				if (!anyMesh)
				{
					return null;
				}
				// Далеко от мира: камера с крохотным far-клипом увидит
				// только наши временные объекты.
				root.transform.position = new Vector3(0f, -5000f, 0f);
				MeshRenderer[] renderers = root.GetComponentsInChildren<MeshRenderer>();
				Bounds bounds = renderers[0].bounds;
				for (int i = 1; i < renderers.Length; i++)
				{
					bounds.Encapsulate(renderers[i].bounds);
				}
				float radius = Mathf.Max(bounds.extents.magnitude, 0.01f);
				Vector3 center = bounds.center;
				camGo = new GameObject("~te3_icon_cam");
				Camera camera = camGo.AddComponent<Camera>();
				camera.enabled = false;
				camera.orthographic = true;
				camera.orthographicSize = radius * 1.15f;
				camera.nearClipPlane = 0.01f;
				camera.farClipPlane = radius * 4f + 10f;
				camera.clearFlags = CameraClearFlags.SolidColor;
				camera.backgroundColor = new Color(0f, 0f, 0f, 0f);
				Vector3 viewDir = new Vector3(0.5f, -0.35f, -0.8f).normalized;
				camGo.transform.position = center + viewDir * (radius * 2f + 5f);
				camGo.transform.LookAt(center);
				keyLight = new GameObject("~te3_icon_key");
				Light key = keyLight.AddComponent<Light>();
				key.type = LightType.Directional;
				key.intensity = 1.15f;
				keyLight.transform.rotation = Quaternion.Euler(38f, -28f, 0f);
				fillLight = new GameObject("~te3_icon_fill");
				Light fill = fillLight.AddComponent<Light>();
				fill.type = LightType.Directional;
				fill.intensity = 0.45f;
				fillLight.transform.rotation = Quaternion.Euler(-25f, 155f, 0f);
				rt = new RenderTexture(size, size, 24, RenderTextureFormat.ARGB32);
				camera.targetTexture = rt;
				camera.Render();
				RenderTexture previous = RenderTexture.active;
				RenderTexture.active = rt;
				Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
				texture.ReadPixels(new Rect(0, 0, size, size), 0, 0);
				texture.Apply();
				RenderTexture.active = previous;
				camera.targetTexture = null;
				// Пустой кадр (материал не отрендерился) нам не нужен —
				// лучше отдаём null и берём иконку-образец.
				Color32[] pixels = texture.GetPixels32();
				bool nonEmpty = false;
				for (int i = 0; i < pixels.Length; i += 16)
				{
					if (pixels[i].a > 8)
					{
						nonEmpty = true;
						break;
					}
				}
				if (!nonEmpty)
				{
					UnityEngine.Object.Destroy(texture);
					return null;
				}
				texture.name = (kind == Kind.Reverser
					? "te3_reverser_handle"
					: "te3_cutout_handle") + "_icon";
				return Sprite.Create(texture, new Rect(0, 0, size, size),
					new Vector2(0.5f, 0.5f), 100f);
			}
			catch (Exception ex)
			{
				TE3Log.Write(logTag, "VR: рендер иконки не удался: " + ex.Message);
				return null;
			}
			finally
			{
				if (rt != null)
				{
					rt.Release();
					UnityEngine.Object.DestroyImmediate(rt);
				}
				if (camGo != null)
				{
					UnityEngine.Object.DestroyImmediate(camGo);
				}
				if (keyLight != null)
				{
					UnityEngine.Object.DestroyImmediate(keyLight);
				}
				if (fillLight != null)
				{
					UnityEngine.Object.DestroyImmediate(fillLight);
				}
				if (root != null)
				{
					UnityEngine.Object.DestroyImmediate(root);
				}
			}
		}
		// Пока рукоятка стоит в гнезде, её локальная поза держится свежей:
		// VRTK при захвате перепривязывает меш к контроллеру, и без этой
		// поддержки к моменту установки поза была бы устаревшей на кадр
		// движения рычага.
		private void RefreshInstalledPose()
		{
			if (!Installed || handle == null || installedParent == null)
			{
				return;
			}
			if (handle.parent != installedParent)
			{
				return;
			}
			installedLocalPos = handle.localPosition;
			installedLocalRot = handle.localRotation;
			installedLocalScale = handle.localScale;
		}
		// Временная диагностика реверсора: по логу видно, двигается ли
		// физический рычаг, пишет ли он в порт и не мешает ли что-то
		// взаимодействию. Работает только при VerboseLog раз в 2 с.
		private void ReverserDiagnostics()
		{
			if (kind != Kind.Reverser || !TE3Log.Verbose
				|| Time.time < nextReverserDiag)
			{
				return;
			}
			nextReverserDiag = Time.time + 2f;
			string port = "?";
			if (SimPortReader.TryGet(car, portId, out FastPort p))
			{
				port = p.Get().ToString("F2");
			}
			string readOut = "?";
			if (SimPortReader.TryGet(car, "reverser.REVERSER", out FastPort r))
			{
				readOut = r.Get().ToString("F2");
			}
			string leverInfo = "нет LeverBase";
			if (lever != null)
			{
				leverInfo = "Value=" + lever.Value.ToString("F2")
					+ " grabbed=" + lever.IsGrabbed()
					+ " allowed=" + lever.InteractionAllowed;
			}
			string rootInfo = "нет корня";
			if (installedParent != null)
			{
				System.Text.StringBuilder names = new System.Text.StringBuilder();
				MonoBehaviour[] comps = installedParent.GetComponents<MonoBehaviour>();
				for (int i = 0; i < comps.Length; i++)
				{
					if (comps[i] == null)
					{
						continue;
					}
					if (names.Length > 0)
					{
						names.Append(',');
					}
					names.Append(comps[i].GetType().Name);
				}
				rootInfo = installedParent.name + "[" + names + "]"
					+ " углы=" + Vec(installedParent.localEulerAngles);
			}
			TE3Log.WriteFile(logTag, "диаг: состояние=" + state
				+ " порт=" + port + " выход=" + readOut
				+ " рычаг=" + leverInfo + " корень=" + rootInfo
				+ " группа=[" + DescribeGroupReversers() + "]"
				+ " игрок_в=" + (PlayerManager.Car != null
					? (PlayerManager.Car == car ? "ЭТАЯ" : "другая") : "нигде"));
		}
		// Порты реверсора ВСЕХ секций этого локомотива одной строкой: без
		// этого не видно, приезжает нейтраль с другой секции по MU-кабелю.
		private string DescribeGroupReversers()
		{
			if (car == null)
			{
				return "?";
			}
			System.Text.StringBuilder sb = new System.Text.StringBuilder(64);
			List<TrainCar> group = Te3Sections.Group(car);
			for (int i = 0; i < group.Count; i++)
			{
				if (sb.Length > 0)
				{
					sb.Append(' ');
				}
				if (group[i] == car)
				{
					sb.Append("*");
				}
				FastPort gp;
				if (SimPortReader.TryGet(group[i], portId, out gp))
				{
					sb.Append(Te3Sections.Name(group[i])).Append('=')
						.Append(gp.Get().ToString("F2"));
				}
				else
				{
					sb.Append(Te3Sections.Name(group[i])).Append("=?");
				}
			}
			return sb.ToString();
		}
		private void CaptureInstalledPose()
		{
			if (handle == null || installedParent == null || handle.parent != installedParent)
			{
				return;
			}
			installedLocalPos = handle.localPosition;
			installedLocalRot = handle.localRotation;
			installedLocalScale = handle.localScale;
			installedLayer = handle.gameObject.layer;
		}
		// ------------------------------------------------------------------
		// Поза «в руках» — как у игровой рации: NonVRRig.attachPoint плюс
		// якорь предмета. Ищем один раз; если риг не появился, повторяем
		// попытку каждые 10 секунд, иначе остаётся поза по умолчанию.
		// ------------------------------------------------------------------
		private void ProbeRadio()
		{
			if (!inside || cam == null || Time.time < radioNextProbe)
			{
				return;
			}
			if (radioRig == null || radioRig.attachPoint == null)
			{
				radioRig = UnityEngine.Object.FindObjectOfType<NonVRRig>();
				if (radioRig == null || radioRig.attachPoint == null)
				{
					radioRig = null;
					if (vrMode)
					{
						// В VR NonVRRig не существует — повторы бессмысленны
						// и каждые 10 с засоряют лог.
						radioNextProbe = float.MaxValue;
						TE3Log.Write(logTag, "рация: в VR NonVRRig не используется,"
							+ " поза удержания по умолчанию");
					}
					else
					{
						radioNextProbe = Time.time + 10f;
						TE3Log.Write(logTag, "рация: NonVRRig не найден, повтор через 10 с");
					}
					return;
				}
			}
			if (radioProbeDone)
			{
				radioNextProbe = float.MaxValue;
				return;
			}
			radioProbeDone = true;
			radioNextProbe = float.MaxValue;
			string anchorName;
			ICustomNonVRGrabAnchor anchor = FindRadioAnchor(out anchorName);
			radioAnchorLocal = anchor != null ? anchor.GetGrabAnchor().localPos : Vector3.zero;
			Vector3 heldWorld = radioRig.attachPoint.TransformPoint(radioAnchorLocal);
			TE3Log.Write(logTag, "рация: attachPoint(камера)="
				+ Vec(cam.transform.InverseTransformPoint(radioRig.attachPoint.position))
				+ ", якорь=" + (anchor != null
					? Vec(radioAnchorLocal) + " (" + anchorName + ")"
					: "не найден — беру точку attachPoint")
				+ ", дистанция до камеры="
				+ Vector3.Distance(cam.transform.position, heldWorld).ToString("F2") + " м");
		}
		private static ICustomNonVRGrabAnchor FindRadioAnchor(out string anchorGoName)
		{
			anchorGoName = null;
			CustomNonVrGrabAnchor[] plain =
				Resources.FindObjectsOfTypeAll<CustomNonVrGrabAnchor>();
			for (int i = 0; i < plain.Length; i++)
			{
				if (plain[i] != null && plain[i].gameObject.scene.IsValid()
					&& IsRadioObject(plain[i].gameObject))
				{
					anchorGoName = plain[i].gameObject.name;
					return plain[i];
				}
			}
			FovBasedNonVRGrabAnchor[] fov =
				Resources.FindObjectsOfTypeAll<FovBasedNonVRGrabAnchor>();
			for (int i = 0; i < fov.Length; i++)
			{
				if (fov[i] != null && fov[i].gameObject.scene.IsValid()
					&& IsRadioObject(fov[i].gameObject))
				{
					anchorGoName = fov[i].gameObject.name;
					return fov[i];
				}
			}
			return null;
		}
		private static bool IsRadioObject(GameObject go)
		{
			Transform t = go.transform;
			for (int i = 0; i < 5 && t != null; i++)
			{
				if (t.name.IndexOf("radio", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
				t = t.parent;
			}
			return false;
		}
		// Подсказка и строка состояния всплывают при наведении на область
		// установки. Дополнительно после входа в кабину она держится
		// 10 секунд, чтобы показать клавиши. Постоянно ничего не висит.
		private bool HintVisible()
		{
			return inside && (aiming || Time.time < hintUntil);
		}
		private string StateName()
		{
			switch (state)
			{
				case HandleState.Stored: return "в инвентаре";
				case HandleState.Carried: return "в руках";
				case HandleState.Installed_Unlocked: return "в гнезде (стопор не зафиксирован)";
				case HandleState.Installed_Locked: return "в гнезде (зафиксировано давлением)";
				default: return "в гнезде";
			}
		}
		private void Report(string message)
		{
			TE3Log.Write(logTag, message
				+ (Installed ? " (рычаг разблокирован)" : " (рычаг заблокирован)"));
			// Каждое локальное изменение состояния заканчивается Report —
			// это единая точка, откуда сеть узнаёт о намерении игрока.
			if (netApplying)
			{
				lastLocalState = state;
				return;
			}

			IHandleNetAdapter adapter = Te3Net.HandleAdapter;
			if (adapter != null && Te3Net.MultiplayerActive && Te3Net.IsAuthority)
			{
				adapter.ApplyHostHandleIntent(this, lastLocalState, netOwner);
				return;
			}

			bool wasInstalled = lastLocalState == HandleState.Installed_Locked
				|| lastLocalState == HandleState.Installed_Unlocked;
			bool nowInstalled = state == HandleState.Installed_Locked
				|| state == HandleState.Installed_Unlocked;

			// Снять установленную рукоятку может только тот, кто её
			// поставил. Проверка до изменения netOwner: иначе владелец
			// уже потерян.
			if (wasInstalled && !nowInstalled
				&& netOwner != Te3Net.NoPlayer
				&& netOwner != Te3Net.LocalPlayerId)
			{
				TE3Log.Write(logTag, "снятие запрещено: рукоятку установил игрок "
					+ netOwner + ", локальный игрок " + Te3Net.LocalPlayerId);
				state = lastLocalState;
				Apply();
				return;
			}

			netRemoteCarried = false;
			if (state == HandleState.Carried)
			{
				netOwner = Te3Net.LocalPlayerId;
			}
			else if (nowInstalled)
			{
				// Установка: владельцем становится установивший. Переход
				// Locked <-> Unlocked владельца не меняет.
				if (!wasInstalled || netOwner == Te3Net.NoPlayer)
				{
					netOwner = Te3Net.LocalPlayerId;
				}
			}
			else
			{
				netOwner = Te3Net.NoPlayer;
			}
			lastLocalState = state;

			if (adapter != null && Te3Net.MultiplayerActive)
			{
				adapter.OnLocalHandleChanged(this);
			}
		}
		private int ActionIndex()
		{
			if (Main.Settings == null)
			{
				return 0;
			}
			return kind == Kind.BrakeCutout
				? Main.Settings.BrakeHandleInteractKey
				: Main.Settings.HandleInteractKey;
		}
		private int StowIndex()
		{
			if (Main.Settings == null)
			{
				return 0;
			}
			return kind == Kind.BrakeCutout
				? Main.Settings.BrakeHandleStowKey
				: Main.Settings.HandleStowKey;
		}
		private KeyCode[] ActionKeys()
		{
			return kind == Kind.BrakeCutout ? BrakeActionKeys : ReverserActionKeys;
		}
		private KeyCode[] StowKeys()
		{
			return kind == Kind.BrakeCutout ? BrakeStowKeys : ReverserStowKeys;
		}
		private static bool Pressed(KeyCode[] keys, int index)
		{
			KeyCode key = keys[Mathf.Clamp(index, 0, keys.Length - 1)];
			return Input.GetKeyDown(key);
		}
		// Попадание по прицелу: проекция точки установки на луч взгляда должна
		// лечь внутрь пятна AimRadius.
		private bool AimedAt(Transform target, float reach)
		{
			Vector3 to = target.position - cam.transform.position;
			float along = Vector3.Dot(to, cam.transform.forward);
			if (along < AimMinDistance || along > reach)
			{
				return false;
			}
			Vector3 spot = cam.transform.position + cam.transform.forward * along;
			return Vector3.Distance(spot, target.position) <= AimRadius;
		}
		// Переносит рукоятку между гнездом и камерой. Меш не копируется, он
		// просто меняет родителя, поэтому исходная поза восстанавливается
		// в точности.
		private void Apply()
		{
			if (handle == null)
			{
				return;
			}
			if (state == HandleState.Stored)
			{
				// В инвентаре меша в мире нет вообще: выключаем объект,
				// но родителем оставляем рычаг, чтобы физика рычага
				// не потеряла содержимое иерархии.
				if (handle.parent != installedParent)
				{
					handle.SetParent(installedParent, false);
				}
				handle.localPosition = installedLocalPos;
				handle.localRotation = installedLocalRot;
				handle.localScale = installedLocalScale;
				handle.gameObject.SetActive(false);
				return;
			}
			if (Installed)
			{
				if (!handle.gameObject.activeSelf)
				{
					handle.gameObject.SetActive(true);
				}
				if (handle.parent != installedParent)
				{
					handle.SetParent(installedParent, false);
				}
				handle.localPosition = installedLocalPos;
				handle.localRotation = installedLocalRot;
				handle.localScale = installedLocalScale;
				handle.gameObject.layer = installedLayer;
				return;
			}
			// Рукоятку держит другой игрок: у себя её не показываем, гнездо
			// занимать мешем тоже нельзя.
			if (netRemoteCarried)
			{
				if (handle.parent != installedParent)
				{
					handle.SetParent(installedParent, false);
				}
				handle.localPosition = installedLocalPos;
				handle.localRotation = installedLocalRot;
				handle.localScale = installedLocalScale;
				handle.gameObject.layer = installedLayer;
				handle.gameObject.SetActive(false);
				return;
			}
			// В VR из инвентаря в руках клон: меш кабины в этот момент
			// не показываем, его роль играет клон. Состояние Carried он
			// получает, например, при перезагрузке интерьера — свежий меш
			// из нового интерьера надо спрятать, а не пускать к камере.
			if (vrMode && cloneInHand)
			{
				if (handle.parent != installedParent)
				{
					handle.SetParent(installedParent, false);
				}
				handle.localPosition = installedLocalPos;
				handle.localRotation = installedLocalRot;
				handle.localScale = installedLocalScale;
				handle.gameObject.layer = installedLayer;
				handle.gameObject.SetActive(false);
				return;
			}
			if (!handle.gameObject.activeSelf)
			{
				handle.gameObject.SetActive(true);
			}
			Engage();
		}
		private void FollowCamera()
		{
			if (cam == null)
			{
				return;
			}
			if (handle.parent != cam.transform)
			{
				handle.SetParent(cam.transform, true);
				handle.localScale = installedLocalScale * CarryScale;
				handle.localRotation = Quaternion.Euler(CarryLocalEuler);
				handle.gameObject.layer = LayerMask.NameToLayer(WorldLayer);
			}
			handle.localPosition = CarryPosition();
		}
		// Позиция «в руках» относительно камеры: строго по центру взгляда.
		// Вторая рукоятка сдвинута на пару сантиметров вбок, чтобы обе не
		// сливались в одну, если держать их одновременно.
		private Vector3 CarryPosition()
		{
			return CarryLocalPos + KindCarryOffset();
		}
		private Vector3 KindCarryOffset()
		{
			return kind == Kind.BrakeCutout ? CutoutCarryOffset : Vector3.zero;
		}
		// Прокси для чужой рукоятки: дубликат виден перед аватаром владельца.
		// Поза владельца приходит из сетевого слоя (IPlayer.Position/RotationY),
		// без него — прячем (старое поведение).
		private void UpdateRemoteProxy()
		{
			bool want = netRemoteCarried && state == HandleState.Carried
				&& Te3Net.MultiplayerActive;
			if (!want)
			{
				if (remoteProxy != null && remoteProxy.activeSelf)
				{
					remoteProxy.SetActive(false);
				}
				return;
			}
			IHandleNetAdapter adapter = Te3Net.HandleAdapter;
			if (adapter == null)
			{
				return;
			}
			Vector3 ownerPos = Vector3.zero;
			float ownerRotY = 0f;
			bool ok = false;
			try
			{
				ok = adapter.TryGetPlayerPose(netOwner, out ownerPos, out ownerRotY);
			}
			catch
			{
				ok = false;
			}
			if (!ok)
			{
				if (remoteProxy != null && remoteProxy.activeSelf)
				{
					remoteProxy.SetActive(false);
				}
				return;
			}
			if (!EnsureRemoteProxy())
			{
				return;
			}
			float rad = ownerRotY * Mathf.Deg2Rad;
			Vector3 fwd = new Vector3(Mathf.Sin(rad), 0f, Mathf.Cos(rad));
			Vector3 right = new Vector3(fwd.z, 0f, -fwd.x);
			Vector3 at = ownerPos + Vector3.up * 1.4f + fwd * 0.45f
				+ right * (kind == Kind.BrakeCutout ? 0.12f : -0.08f);
			remoteProxy.transform.position = at;
			remoteProxy.transform.rotation =
				Quaternion.Euler(0f, ownerRotY, 0f) * Quaternion.Euler(-30f, 0f, -12f);
			if (!remoteProxy.activeSelf)
			{
				remoteProxy.SetActive(true);
			}
		}
	private bool EnsureRemoteProxy()
	{
		if (remoteProxy != null)
		{
			return true;
		}
		Mesh mesh = null;
		Material[] mats = null;
		if (handle != null)
		{
			CacheProxyAssets();
		}
		if (kind == Kind.BrakeCutout)
		{
			mesh = proxyMeshCutout;
			mats = proxyMatsCutout;
		}
		else
		{
			mesh = proxyMeshReverser;
			mats = proxyMatsReverser;
		}
		if (mesh == null)
		{
			return false;
		}
		try
		{
			GameObject go = new GameObject("TE3HandleProxy_" + kind + "_" + instanceNo);
			go.AddComponent<MeshFilter>().sharedMesh = mesh;
			MeshRenderer renderer = go.AddComponent<MeshRenderer>();
			if (mats != null && mats.Length > 0)
			{
				renderer.sharedMaterials = mats;
			}
			go.transform.localScale = Vector3.one * CarryScale;
			go.layer = LayerMask.NameToLayer(WorldLayer);
			go.SetActive(false);
			remoteProxy = go;
			TE3Log.Write(logTag, "прокси для чужой рукоятки построен (кабина "
				+ (handle != null ? "загружена" : "не загружена — взят из кэша") + ")");
			return true;
		}
		catch
		{
			return false;
		}
	}
	// Запомнить меш/материалы для прокси. Звать при каждой discovery —
	// дёшево (две GetComponent), а кэш переживает выгрузку интерьера.
	private void CacheProxyAssets()
	{
		if (handle == null)
		{
			return;
		}
		try
		{
			MeshFilter srcFilter = handle.GetComponentInChildren<MeshFilter>(true);
			MeshRenderer srcRenderer =
				handle.GetComponentInChildren<MeshRenderer>(true);
			if (srcFilter == null || srcFilter.sharedMesh == null
				|| srcRenderer == null)
			{
				return;
			}
			if (kind == Kind.BrakeCutout)
			{
				proxyMeshCutout = srcFilter.sharedMesh;
				proxyMatsCutout = srcRenderer.sharedMaterials;
			}
			else
			{
				proxyMeshReverser = srcFilter.sharedMesh;
				proxyMatsReverser = srcRenderer.sharedMaterials;
			}
		}
		catch
		{
		}
	}
		private void DestroyRemoteProxy()
		{
			if (remoteProxy != null)
			{
				try
				{
					UnityEngine.Object.Destroy(remoteProxy);
				}
				catch
				{
				}
				remoteProxy = null;
			}
		}
		// Готовим меш к переносу: снимаем с физики рычага и гасим слой,
		// чтобы рукоятка в руках не перехватывала наведение.
		//
		// Позу для возврата снимаем здесь, а не при поиске мешей: рычаг за это
		// время могли повернуть, и восстановление старого угла выкидывало
		// рукоятку в нейтраль.
		private void Engage()
		{
			if (handle == null)
			{
				return;
			}
			if (handle.parent == installedParent)
			{
				// Снимаем позу именно в момент, когда меш ещё в гнезде.
				installedParent = handle.parent;
				installedLocalPos = handle.localPosition;
				installedLocalRot = handle.localRotation;
				installedLocalScale = handle.localScale;
				installedLayer = handle.gameObject.layer;
				handle.SetParent(null, true);
			}
			handle.gameObject.layer = LayerMask.NameToLayer(WorldLayer);
		}
		// Возврат меша рычагу: без этого при выгрузке интерьера physics
		// жалуется на удалённый rigidbody, а при пересборке кабины старая
		// рукоятка остаётся висеть на камере.
		private void Release()
		{
			if (handle == null)
			{
				return;
			}
			if (installedParent != null)
			{
				handle.SetParent(installedParent, false);
			}
			handle.localPosition = installedLocalPos;
			handle.localRotation = installedLocalRot;
			handle.localScale = installedLocalScale;
			if (handle.gameObject.activeSelf != true)
			{
				handle.gameObject.SetActive(true);
			}
			handle.gameObject.layer = installedLayer;
		}
		// Меш в руках при выгруженном интерьере: привязка к корню своей секции,
		// чтобы он не висел в корне сцены и не ехал за камерой.
		private void KeepCarriedHandleWithCar()
		{
			if (handle == null || car == null)
			{
				return;
			}
			if (handle.parent != car.transform)
			{
				handle.SetParent(car.transform, true);
			}
		}
}
}
