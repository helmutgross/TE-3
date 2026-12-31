using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityModManagerNet;
using Object = UnityEngine.Object;

namespace TE3Logic
{
	// Коды огней АЛСН. Порядок совпадает с М62, чтобы лампы можно было
	// описывать одним числом и переносить настройки из другого мода.
	public static class AlsnLampCode
	{
		public const int Green = 0;
		public const int Yellow = 1;
		public const int YellowRed = 2;
		public const int Red = 3;
		public const int White = 4;
	}

	// Состояние пути впереди локомотива.
	public struct AlsnTrackState
	{
		public int LampCode;
		public float CurrentSpeedKmh;
		public float NextSpeedKmh;
		public float DistanceToLimitM;
		public bool FromExternalSource;

		public AlsnTrackState(int lampCode, float currentSpeedKmh, float nextSpeedKmh,
			float distanceToLimitM, bool fromExternalSource)
		{
			LampCode = lampCode;
			CurrentSpeedKmh = currentSpeedKmh;
			NextSpeedKmh = nextSpeedKmh;
			DistanceToLimitM = distanceToLimitM;
			FromExternalSource = fromExternalSource;
		}
	}

	// Источник лампы. Реализуется AlsnSignalsProvider (рефлексия к
	// Signals.Game/DVSignals) прямо в основной сборке. Если мода сигналов
	// нет — используется SignBasedAlsnProvider по знакам скорости.
	public interface IAlsnLampProvider
	{
		bool TryGetLampState(TrainCar car, out AlsnTrackState state);
	}

	// Реестр провайдеров. Заполняется AlsnBridge, когда сигнальный мод
	// загружен и готов; иначе остаётся null и работает SignBased.
	public static class AlsnLampRegistry
	{
		public static IAlsnLampProvider Provider;

		public static void Clear()
		{
			Provider = null;
		}
	}

	// Лампы АЛСН на пульте. Обновление раз в 0,1 с, как в М62: чаще
	// нет смысла, а реже лампы отстают от проезжаемого сигнала.
	public class AlsnSystem : MonoBehaviour
	{
		private const float UpdateIntervalS = 0.1f;
		// Кэш разрешения огня (рефлексия дорогая).
		private const float LampCacheS = 0.3f;
		private int cachedLamp = -1;
		private float cachedLampDistance;
		private float lampCacheTime;
		// Пульс состояния АЛСН (с источником и
		// дистанцией), чтобы отвал провайдера был виден.
		private float heartbeatTimer;
		private const float HeartbeatIntervalS = 30f;
		// Дозыв сводки сигналов, пока мир не
		// назначит аспекты.
		private float inventoryProbeTimer;
		private const float InventoryProbeIntervalS = 5f;
		// Красный держим сразу: ждать 0,4 с на запрещающий огонь опасно.
		// Остальные огни фильтруем, иначе лампа дрожит на границе.
		private const float LampSwitchDelayS = 0.4f;
		private const float RedForcedDistanceM = 100f;

		private bool isInitialized;
		private float lastUpdate;
		private TrainCar car;
		// Имена портов в sim не всегда пишутся одинаково, поэтому ищем
		// без учёта регистра — как в кране 395.
		private readonly Dictionary<string, FastPort> fPorts =
			new Dictionary<string, FastPort>(StringComparer.OrdinalIgnoreCase);

		private int stableLampCode = AlsnLampCode.White;
		private int pendingLampCode = AlsnLampCode.White;
		private float pendingLampTimer;
		private float lastLoggedLampCode = -1f;
		private bool lampColorsApplied;

		// ЭПК: ключ, кнопка РБ и кран пневматики. Логика тика — один в
		// один из старого мода (Te3EpkLogic), кран добавлен сверху:
		// закрытый кран при начале движения или закрытый на ходу —
		// срыв с экстренным, выход — открыть кран и РБ на стоянке.
		private IEpkLogic epkLogic;
		private EpkLogicMode activeEpkMode;
		private bool lastRb;
		private float lastEpkKey;
		private bool kranTrip;
		// Флаг изменения состояния ключа ЭПК: пишем в лог только при
		// переходе "вкл/выкл", а не каждые 0.1 с, чтобы не заспамить.
		private bool epkKeyOffLogged;
		// Таймер периодического дампа состояния ЭПК (раз в секунду),
		// чтобы в логе было видно, на какой секции находится срыв и почему.
		private float lastEpkStateLog;

		// Цвета огней. Индикаторы в интерьере по умолчанию белые, а
		// яркостью занимается штатный LampControl — значит цвет задаём
		// мы сами, иначе все пять ламп светятся одинаково.
		private static readonly Dictionary<string, Color> LampColors =
			new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
			{
				{ "Z", new Color(0.10f, 1.00f, 0.25f) },
				{ "ZH", new Color(1.00f, 0.80f, 0.05f) },
				{ "ZHK", new Color(1.00f, 0.42f, 0.03f) },
				{ "K", new Color(1.00f, 0.06f, 0.03f) },
				{ "B", new Color(0.92f, 0.95f, 1.00f) }
			};

		// Цвет лампы уходит в emission через MaterialPropertyBlock, и
		// HDR-значения там честно учитываются движком.
		//
		// Яркость пятна и отсвет на панели — разные вещи, и регулируются
		// разными источниками: пятно это emission самой лампы, отсвет —
		// точечный свет. Поэтому emission поднимаем, а свет и его
		// радиус режем: иначе лампа заливает полпульта, а сама тусклая.
		private const float EmissionBoost = 1.25f;
		private const float GlareBoost = 1.0f;
		// Заливка — это только точечный свет. Пятно лампы её не касается,
		// поэтому уменьшаем вдвое по множителю, а не общую яркость.
		private const float LightIntensityBoost = 0.4f * 0.6667f;
		// Радиус света: подсветка должна быть пятном у лампы, а не
		// заливкой половины кабины.
		private const float LightRangeBoost = 0.35f * 0.6667f;

		private static MethodInfo onValueSetMethod;

		// Подписка на InteriorLoaded инстансная, а не статическая: секций
		// тепловоза может быть несколько, и общий флаг на всех отдавал бы
		// подписку первой секции — вторая не покрасила бы лампы никогда.
		// Раньше здесь был static, и вторая секция оставалась белой.
		private bool interiorEventHooked;

		private void Start()
		{
			car = GetComponent<TrainCar>();
			// Цвета задаём по событию загрузки интерьера: лампы живут
			// внутри кабины, а она появляется позже сима.
			if (car != null && !interiorEventHooked)
			{
				car.InteriorLoaded += OnInteriorLoaded;
				interiorEventHooked = true;
			}
			// Как и кран 395, инициализацию запускаем сразу: лампы нужны
			// только на локомотиве игрока, а проверка стоит в Update.
			StartCoroutine(InitRoutine());
		}

		private void OnInteriorLoaded(GameObject interior)
		{
			lampColorsApplied = false;
			ApplyLampColors();
		}

		// Красим индикаторы ламп в цвета огней. Цвет применяется в
		// IndicatorEmission через MaterialPropertyBlock, поэтому смена
		// материала бесполезна — меняем само поле и обновляем лампу.
		private void ApplyLampColors()
		{
			if (lampColorsApplied || car == null || car.loadedInterior == null)
			{
				return;
			}
			Transform alsnRoot = FindAlsnRoot(car.loadedInterior.transform);
			if (alsnRoot == null)
			{
				return;
			}
			if (onValueSetMethod == null)
			{
				onValueSetMethod = typeof(IndicatorEmission).GetMethod("OnValueSet",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			string report = "";
			string lightInfo = "";
			foreach (KeyValuePair<string, Color> pair in LampColors)
			{
				Transform lamp = FindChildByName(alsnRoot, pair.Key);
				if (lamp == null)
				{
					report += pair.Key + "=нет ";
					continue;
				}
				// HDR-цвет: emission умножается на яркость лампы, и
				// значения больше единицы дают пересвет.
				Color emission = HDR(pair.Value, EmissionBoost);
				int painted = 0;
				IndicatorEmission[] indicators = lamp.GetComponentsInChildren<IndicatorEmission>(true);
				foreach (IndicatorEmission indicator in indicators)
				{
					if (indicator == null)
					{
						continue;
					}
					indicator.emissionColor = emission;
					// Блик рисуется своим цветом, иначе остаётся белым.
					if (indicator.glareRenderer != null)
					{
						indicator.glareColor = HDR(pair.Value, GlareBoost);
					}
					Light light = indicator.emissionLight;
					if (light != null)
					{
						light.color = pair.Value;
						// Яркость света задаёт сам LampControl, поэтому
						// трогаем только коэффициент и радиус.
						light.intensity = Mathf.Max(light.intensity, 1f) * LightIntensityBoost;
						light.range = Mathf.Max(light.range, 1f) * LightRangeBoost;
						lightInfo = "свет=" + light.intensity.ToString("F2")
							+ " радиус=" + light.range.ToString("F2") + "м";
					}
					// Цвет применяется только при смене значения, поэтому
					// принудительно пересчитываем emission.
					if (onValueSetMethod != null)
					{
						onValueSetMethod.Invoke(indicator, null);
					}
					painted++;
				}
				// Подсветка лампает свой свет: красим все источники в
				// поддереве, даже если они не привязаны к индикатору.
				Light[] lights = lamp.GetComponentsInChildren<Light>(true);
				foreach (Light extra in lights)
				{
					if (extra == null || extra.color != Color.white)
					{
						continue;
					}
					extra.color = pair.Value;
					extra.intensity = Mathf.Max(extra.intensity, 1f) * LightIntensityBoost;
					extra.range = Mathf.Max(extra.range, 1f) * LightRangeBoost;
				}
				report += pair.Key + "=" + painted + " ";
			}
			lampColorsApplied = true;
			TE3Log.Write("ALSN", "цвета ламп: " + report
				+ " пятно=" + EmissionBoost.ToString("F2")
				+ " блик=" + GlareBoost.ToString("F2")
				+ " " + lightInfo
				+ " | секция=" + Te3Sections.Name(car));
		}

		// Цвет с усилением: emission пропускает через себя HDR-значения,
		// а обычный Color их обрезает единицей.
		private static Color HDR(Color color, float boost)
		{
			return new Color(color.r * boost, color.g * boost, color.b * boost, 1f);
		}

		private static Transform FindAlsnRoot(Transform root)
		{
			if (root == null)
			{
				return null;
			}
			foreach (Transform child in root)
			{
				if (child.name == "Alsn" && child.parent != null && child.parent.name == "LAMPS")
				{
					return child;
				}
				Transform found = FindAlsnRoot(child);
				if (found != null)
				{
					return found;
				}
			}
			return null;
		}

		// Ищем именно по имени сегмента, а не через Contains: иначе
		// лампа "ZH" нашлась бы вместо "Z".
		private static Transform FindChildByName(Transform parent, string name)
		{
			foreach (Transform child in parent)
			{
				if (string.Equals(child.name, name, StringComparison.OrdinalIgnoreCase))
				{
					return child;
				}
			}
			return null;
		}

		private void OnDestroy()
		{
			StopAllCoroutines();
			isInitialized = false;
			fPorts.Clear();
			SimPortReader.Forget(car);
			if (car != null && interiorEventHooked)
			{
				car.InteriorLoaded -= OnInteriorLoaded;
				interiorEventHooked = false;
			}
		}

		private IEnumerator InitRoutine()
		{
			if (car == null)
			{
				car = GetComponent<TrainCar>();
			}
			int retries = 0;
			Component sim = null;
			PropertyInfo flowProp = null;
			while (sim == null && retries < 20)
			{
				yield return new WaitForSeconds(0.5f);
				retries++;
				Component[] children = GetComponentsInChildren<Component>(true);
				foreach (Component child in children)
				{
					if (child == null)
					{
						continue;
					}
					flowProp = child.GetType().GetProperty("SimulationFlow",
						BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (flowProp != null)
					{
						sim = child;
						break;
					}
				}
			}
			if (sim != null && flowProp != null)
			{
				object flow = flowProp.GetValue(sim, null);
				if (flow != null)
				{
					// Исключение внутри корутины Unity показывает только в
					// своей консоли, поэтому ловим и пишем в наш лог сами.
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
								string key = entry.Key.ToString();
								PropertyInfo valueProp = entry.Value.GetType().GetProperty("Value");
								if (valueProp == null)
								{
									continue;
								}
								fPorts[key] = new FastPort(entry.Value, valueProp);
							}
						}
					}
					catch (Exception ex)
					{
						TE3Log.Write("ALSN", "ОШИБКА разбора портов: " + ex);
						yield break;
					}
				}
			}
			isInitialized = true;
			// Интерьер мог загрузиться до того, как мы подписались.
			ApplyLampColors();
			TE3Log.Write("ALSN", "секция=" + Te3Sections.Name(car)
				+ " портов в sim=" + fPorts.Count
				+ ", найдено ламп=" + CountLampPorts()
				+ ", портов ЭПК=" + CountEpkPorts()
				+ ", провайдер=" + (AlsnLampRegistry.Provider != null ? "DVSignals" : "нет")
				+ ", " + Te3Sections.Describe(car));
		}

		private int CountLampPorts()
		{
			if (fPorts == null)
			{
				return 0;
			}
			int n = 0;
			foreach (string id in LampPortIds)
			{
				if (fPorts.ContainsKey(id))
				{
					n++;
				}
			}
			return n;
		}

		// Сколько портов ЭПК видно в симе: ключ, РБ, кран (с учётом
		// старых имён). Должно быть 3 — иначе в префабе не хватает порта.
		private int CountEpkPorts()
		{
			if (fPorts == null)
			{
				return 0;
			}
			int n = 0;
			if (fPorts.ContainsKey(PortEpkKey) || fPorts.ContainsKey(PortEpkKeyLegacy))
			{
				n++;
			}
			if (fPorts.ContainsKey(PortRb) || fPorts.ContainsKey(PortRbLegacy))
			{
				n++;
			}
			if (fPorts.ContainsKey(PortEpkKran))
			{
				n++;
			}
			return n;
		}

		private float GetVal(string id)
		{
			if (fPorts == null || !fPorts.TryGetValue(id, out FastPort port))
			{
				return 0f;
			}
			return port.Get();
		}

		private void SetVal(string id, float value)
		{
			if (fPorts != null && fPorts.TryGetValue(id, out FastPort port))
			{
				port.Set(value);
			}
		}

		// Порты ламп ТЭ-3. Имена заданы пользователем и отличаются от
		// модальных (Alsn_Green_Control и т.д.).
		private static readonly string[] LampPortIds =
		{
			"alsn_z.EXT_IN",
			"alsn_zh.EXT_IN",
			"alsn_zhk.EXT_IN",
			"alsn_k.EXT_IN",
			"alsn_b.EXT_IN"
		};

		private void Update()
		{
			if (!isInitialized)
			{
				return;
			}
			// Фильтра по PlayerManager.Car здесь больше нет намеренно.
			// У двухсекционного ТЭ-3 секции смотрят в разные стороны, и
			// каждая обязана показывать свой огонь, а не тот, где сидит
			// машинист. Настоящий ТЭ-3 — одна кабина на секцию, так что
			// лампы нужны обеим. На незанятой секции Update крутится вхолостую,
			// но писать в порты нам не мешает: это единственный способ
			// держать правильный огонь при переходе машиниста в другую кабину.
			lastUpdate += Time.deltaTime;
			if (lastUpdate > UpdateIntervalS)
			{
				RunLogic(lastUpdate);
				lastUpdate = 0f;
			}
			// Сводка сигналов при загрузке мира попадает в лог
			// до назначения аспектов — дозываем
				// повторов раз в 5 с (сам провайдер
			// держит свой троттлинг и латч).
				inventoryProbeTimer += Time.deltaTime;
			if (inventoryProbeTimer >= InventoryProbeIntervalS)
			{
				inventoryProbeTimer = 0f;
				AlsnBridge.TryRefreshInventory();
			}
		}

		private void RunLogic(float dt)
		{
			// Клиент не считает АЛСН сам: код огня авторитетно определяет
			// хост, а порты ламп приходят по сети. Иначе локальный расчёт
			// дерётся с сетевым и огни «мигают».
			if (!Te3Net.IsAuthority)
			{
				return;
			}

			// Ведущая по ЭПК — секция с вставленной рукояткой 367
			// (CutoutHandleInstalled). На ведомой секции ЭПК не работает
			// indépendamment: лампа, срыв, сброс нагрузки — всё берётся с
			// ведущей кабины. Ключ ЭПК на ведомой кабине включать не надо.
			bool isEpkLead = car != null && DetachableHandle.CutoutHandleInstalled(car);

			EnsureEpkLogic();

			// Предохранитель ЭПК: без него ключ ЭПК не вставляется.
			float epkFuse = GetFirstVal("EPK_FUSE.EXT_IN", "EPK_Fuse.EXT_IN");
			float epkKey = epkFuse >= 0.5f
				? GetFirstVal(PortEpkKey, PortEpkKeyLegacy)
				: 0f;
			bool rbPressed = GetFirstVal(PortRb, PortRbLegacy) > 0.5f;
			bool rbEdge = rbPressed && !lastRb;
			lastRb = rbPressed;

			// На ведомой секции не читаем локальный ключ ЭПК — он не должен
			// блокировать дроссель. Ключ на ведущей уже проверяется через
			// LeadEpkKeyEnabled().
			if (!isEpkLead)
			{
				// На ведомой секции ЭПК полностью отключён:
				// нет срыва, нет санкции, нет свистка, нет клапана,
				// дроссель не блокируется локальным ключом.
				// Всё управляется только с ведущей кабины.
				SetAllLamps(0f);
				return;
			}

		// Ключ выключен: ЭПК молчит, АЛСН погашен, как в старом моде.
		// Разрядку при этом закрываем сразу: восстановление идёт вручную
		// (ручка в экстренное, зарядка ТМ), клапан ЭПК больше не держит.
		if (epkKey < 0.5f)
		{
			lastEpkKey = 0f;
			kranTrip = false;
			kranClosedMovingTimer = 0f;
			SetEpkVent(false);
			if (epkLogic != null)
			{
				epkLogic.Reset();
			}
			SetEpkVal("EPK_Zvuk.EXT_IN", 0f);
			SetEpkVal("EPK_control.EXT_IN", 0f);
			SetAllLamps(0f);
			// Ключ ЭПК выключен — схема тяги не собирается:
			// на тепловозе ключ ЭПК стоит в цепи управления,
			// поэтому держим дроссель на нуле — позиция
			// контроллера тяги не даёт.
			//
			// НО: если ключ ЭПК включён в РАБОЧЕЙ кабине, цепь управления
			// собрана от неё, и ведомая секция обязана тянуть (её порт
			// дросселя ведёт ForwardLeaderCommands). Раньше выключенный
			// ключ на ведомой секции обнулял дроссель каждые 0.1 с, и тяга
			// пропадала при выключенном ЭПК в ведомой кабине (проверено в
			// игре 04.12.2026).
			if (!LeadEpkKeyEnabled())
			{
				if (!epkKeyOffLogged)
				{
					epkKeyOffLogged = true;
					TE3Log.Write("ЭПК", "ключ ЭПК выключен на ведущей секции — дроссель обнулён, тяга заблокирована");
				}
				SetVal("throttle.EXT_IN", 0f);
			}
			else if (epkKeyOffLogged)
			{
				epkKeyOffLogged = false;
				TE3Log.Write("ЭПК", "ключ ЭПК включён на ведущей секции — дроссель разблокирован");
			}
			return;
		}

			bool epkEnabledEdge = lastEpkKey < 0.5f;
			lastEpkKey = epkKey;
			// Скорость только через dot: GetForwardSpeed()
			// делит на масштаб трансформа, а у префаба
			// ТЭ-3 он неединичный — даёт ≈0 при
			// реальных 100+ км/ч, и срыв по крану ЭПК
			// никогда не срабатывал.
			float speedKmh = ForwardSpeedKmh();

			// Кран ЭПК: не открыт к началу езды или закрыт на ходу — срыв.
			// Лампы при срыве не гасим: огонь должен остаться виден.
			bool kranOpen = GetVal(PortEpkKran) > 0.5f;
			// Кран ЭПК закрыт на ходу: по ПТЭ срыв происходит
			// не мгновенно, а после трогания — через
			// EpkCockTripDelayS секунд: полная разрядка ТМ
			// и экстренное торможение.
			if (!kranOpen && speedKmh >= KranTripSpeedKmh)
			{
				if (kranClosedMovingTimer <= 0f)
				{
					TE3Log.Write("EPK", "кран ЭПК закрыт на ходу: скорость="
						+ speedKmh.ToString("F1") + " км/ч — до срыва "
						+ EpkCockTripDelayS.ToString("F0") + " с | секция="
						+ Te3Sections.Name(car));
				}
				kranClosedMovingTimer += dt;
				if (kranClosedMovingTimer >= EpkCockTripDelayS)
				{
					if (!kranTrip)
					{
						TE3Log.Write("EPK", "срыв: кран ЭПК закрыт, скорость=" + speedKmh.ToString("F1")
							+ " | секция=" + Te3Sections.Name(car));
					}
					kranTrip = true;
				}
			}
			else
			{
				kranClosedMovingTimer = 0f;
			}
		if (kranTrip)
		{
			if (epkLogic != null)
			{
				epkLogic.Reset();
			}
			SetEpkVal("EPK_control.EXT_IN", 1f);
			SetEpkVal("EPK_Zvuk.EXT_IN", 1f);
			SetEpkVent(true);
			SetVal("throttle.EXT_IN", 0f);
			if (kranOpen && speedKmh < KranRecoverSpeedKmh && rbEdge)
			{
				kranTrip = false;
				SetEpkVent(false);
				SetEpkVal("EPK_control.EXT_IN", 0f);
				SetEpkVal("EPK_Zvuk.EXT_IN", 0f);
					TE3Log.Write("EPK", "восстановление после срыва крана по РБ"
						+ " | секция=" + Te3Sections.Name(car));
				}
				return;
			}

			// Разрешение огня дёргаем кэш 0,3 с: внутри до 16
			// рефлективных вызовов ходка + аллокации
			// списков/предикатов. На двух секциях это
			// сотни операций в секунду.
			if (lampCacheTime <= 0f || Time.time - lampCacheTime >= LampCacheS)
			{
				cachedLamp = ResolveLampCode(out cachedLampDistance);
				lampCacheTime = Time.time;
			}
			int raw = cachedLamp;
			float distance = cachedLampDistance;
			// Пульс раз в 30 с: в логе всегда видно
			// состояние провайдера без построчного
			// дампа инвентаризации (как у М62).
			heartbeatTimer += dt;
			if (heartbeatTimer >= HeartbeatIntervalS)
			{
				heartbeatTimer = 0f;
				TE3Log.Write("ALSN", "пульс: секция=" + Te3Sections.Name(car)
					+ " провайдер=" + (AlsnLampRegistry.Provider != null ? "DVSignals" : "нет (знаки)")
					+ " огонь=" + LampName(raw) + " дист="
					+ (float.IsInfinity(distance) ? "-" : distance.ToString("F0") + " м")
					+ " стабильный=" + LampName(stableLampCode));
			}
			stableLampCode = Stabilize(raw, distance, dt);
			SetLampOutputs(stableLampCode);
			LogLamp(stableLampCode, raw, distance);

			float brakePressure = car.brakeSystem != null ? car.brakeSystem.brakeCylinderPressure : 1f;
			float throttleVal = GetVal("throttle.EXT_IN");
			bool shuntingMode = GetVal("ext_alsn_mode.EXT_IN") > 0.5f;
			EpkConfig cfg = BuildEpkConfig();
			shuntingMode = shuntingMode || cfg.ShuntingDefault;
		// На ведомой секции не запускаем собственную логику ЭПК: срыв,
		// санкция, сброс нагрузки — всё берётся с ведущей кабины.
		if (isEpkLead && epkLogic != null)
		{
			epkLogic.Tick(stableLampCode, speedKmh, rbPressed, rbEdge, epkEnabledEdge,
				brakePressure, throttleVal, shuntingMode, cfg, dt, SetEpkVal);
			// Разрядку держит состояние логики, а не записи в порт ручки:
			// ручка при срыве остаётся где была.
			SetEpkVent(epkLogic.Tripped);
		}

		// Периодический дамп состояния ЭПК: раз в секунду пишем, какая
		// секция ведущая по ЭПК, есть ли срыв, открыт ли кран, какая скорость.
		// На ведомой секции пишем только один раз при переходе состояния,
		// чтобы не заспамить лог.
		if (Time.time - lastEpkStateLog >= 1f)
		{
			lastEpkStateLog = Time.time;
			string state = isEpkLead
				? $"ведом{Te3Sections.Name(car)}: кран={(kranOpen ? "откр" : "закрыт")}, срыв={(kranTrip ? "ДА" : "нет")}, вент={(behaviorEpkVentOpen ? "откр" : "закр")}, скорость={speedKmh:F1} км/ч, порог={KranTripSpeedKmh:F0} км/ч"
				: $"ведом{Te3Sections.Name(car)}: ЭПК отключён (управление с ведущей кабины)";
			TE3Log.Write("ЭПК", state);
		}
	}

	private bool behaviorEpkVentOpen
	{
		get
		{
			if (car == null) return false;
			var b = car.GetComponent<TE3_395_Behavior>();
			return b != null && b.EpkVentOpen;
		}
	}

	// Обёртка записи портов ЭПК: свисток дублируем в созданный порт
	// zvukepk, старый EPK_Zvuk тоже пишем — мало ли что к нему привязано.
	// Порта EPK_control в префабе нет, а читает его никто (только записи
	// из логик) — такие записи отбрасываем, сами логики не трогаем.
	// Тормоз логики тоже только пишут (TrainBrake.EXT_IN): ручка крана
	// при срыве НЕ двигается, магистраль разряжает клапан ЭПК
	// (TE3_395_Behavior.EpkVentOpen) — эти записи тоже отбрасываем.
	private void SetEpkVal(string id, float value)
	{
		if (string.Equals(id, PortEpkControl, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		if (string.Equals(id, PortTrainBrakeLegacy, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		SetVal(id, value);
		if (string.Equals(id, PortEpkWhistleLegacy, StringComparison.OrdinalIgnoreCase))
		{
			SetVal(PortEpkWhistle, value);
		}
	}

	// Разрядка магистрали от ЭПК: открывает/закрывает клапан на поведении
	// секции, пишет в лог только переходы. Ручку крана не трогаем вовсе.
	private void SetEpkVent(bool open)
	{
		if (car == null)
		{
			return;
		}
		TE3_395_Behavior behavior = car.GetComponent<TE3_395_Behavior>();
		if (behavior == null || behavior.EpkVentOpen == open)
		{
			return;
		}
		behavior.EpkVentOpen = open;
		TE3Log.Write("EPK", "разрядка магистрали "
			+ (open ? "ОТКРЫТА (срыв, ручка крана не двигается)"
				: "закрыта — ключ ЭПК выключен, дальше вручную: ручку в экстренное, зарядить ТМ")
			+ " | секция=" + Te3Sections.Name(car));
	}

		// Порты ЭПК ТЭ-3: ключ, кнопка РБ, кран пневматики. Вторые имена —
		// старые модальные (М62), на случай той же схемы портов.
		// Свисток ЭПК звучит через созданный порт zvukepk: каждую запись
		// старого EPK_Zvuk зеркалим в него (см. SetEpkVal).
		private const string PortEpkKey = "kluchEPK.EXT_IN";
		private const string PortEpkKeyLegacy = "Kluch_EPK.EXT_IN";
		private const string PortRb = "RB1.EXT_IN";
		private const string PortRbLegacy = "Knopka_RB.EXT_IN";
		private const string PortEpkKran = "kranEPK.EXT_IN";
		private const string PortEpkWhistle = "zvukepk.EXT_IN";
		private const string PortEpkWhistleLegacy = "EPK_Zvuk.EXT_IN";
		private const string PortEpkControl = "EPK_control.EXT_IN";
		private const string PortTrainBrakeLegacy = "TrainBrake.EXT_IN";

		// Скорость начала движения для срыва по крану и скорость
		// восстановления (те же 5/2 км/ч, что в логиках ЭПК).
		private const float KranTripSpeedKmh = 5f;
		// Задержка срыва по закрытому крану ЭПК на ходу (ПТЭ).
		private const float EpkCockTripDelayS = 10f;
		// Таймер накопления для выдержки.
		private float kranClosedMovingTimer;
		private const float KranRecoverSpeedKmh = 2f;

		private float GetFirstVal(string primary, string fallback)
		{
			if (fPorts != null)
			{
				if (fPorts.TryGetValue(primary, out FastPort port))
				{
					return port.Get();
				}
				if (fallback != null && fPorts.TryGetValue(fallback, out FastPort second))
				{
					return second.Get();
				}
			}
			return 0f;
		}

		// Включён ли ключ ЭПК (с учётом предохранителя) на ведущей секции
		// локомотива. Ведущая — та, в которую вставлена рукоятка блокировки 367
		// (CutoutHandleInstalled). Если рукоятки нигде нет — откатываемся к
		// головной секции MU-группы (group[0]).
		//
		// Раньше выключенный ключ в ведомой кабине гАШИЛ контроллер своей
		// секции — дроссель обнулялся каждые 0.1 с (AlsnCore.key-off):
		// тяга пропадала при выключенном ЭПК на ведомой секции. По
		// электрической схеме достаточно включить ЭПК в рабочей кабине:
		// цепь управления собирается от неё, ведомые секции повторяют.
		private bool LeadEpkKeyEnabled()
		{
			TrainCar lead = null;
			if (car != null)
			{
				// Сначала ищем секцию с вставленной рукояткой 367 (как в
				// Te3LoadLampSystem) — это истинный признак ведущей кабины.
				List<TrainCar> group = Te3Sections.Group(car);
				for (int i = 0; i < group.Count; i++)
				{
					if (DetachableHandle.CutoutHandleInstalled(group[i]))
					{
						lead = group[i];
						break;
					}
				}
				// Фолбэк: головная секция группы.
				if (lead == null && group.Count > 0)
				{
					lead = group[0];
				}
			}
			if (lead == null)
			{
				return false;
			}
			if (lead == car)
			{
				return EpkKeyValue(car) && epkKeyLocal();
			}
			// Пересчитывать чужой порт каждый тик дорого, поэтому раз в
			// 0.5 с: ключ — положение рычага, он не меняется мгновенно.
			if (Time.time < leadEpkNextProbe)
			{
				return leadEpkCached;
			}
			leadEpkNextProbe = Time.time + 0.5f;
			leadEpkCached = EpkKeyValue(lead);
			return leadEpkCached;
		}

		private float leadEpkNextProbe;
		private bool leadEpkCached;

		private bool epkKeyLocal()
		{
			float fuse = GetFirstVal("EPK_FUSE.EXT_IN", "EPK_Fuse.EXT_IN");
			return fuse >= 0.5f;
		}

		private static bool EpkKeyValue(TrainCar other)
		{
			if (other == null)
			{
				return false;
			}
			FastPort port;
			if (SimPortReader.TryGet(other, PortEpkKey, out port) && port.Get() >= 0.5f
				|| SimPortReader.TryGet(other, PortEpkKeyLegacy, out port) && port.Get() >= 0.5f)
			{
				return true;
			}
			return false;
		}

		private void EnsureEpkLogic()
		{
			EpkLogicMode mode = Te3Net.SimulationSettings != null ? Te3Net.SimulationSettings.EpkMode : EpkLogicMode.Simplified;
			if (epkLogic == null || activeEpkMode != mode)
			{
				activeEpkMode = mode;
				epkLogic = mode == EpkLogicMode.Realistic ? (IEpkLogic)new RzdPteEpkLogic() : new SimplifiedEpkLogic();
				epkLogic.Reset();
			}
		}

		private static EpkConfig BuildEpkConfig()
		{
			if (Te3Net.SimulationSettings != null)
			{
				return new EpkConfig
				{
					PeriodGreenYellow = Te3Net.SimulationSettings.EpkPeriodGreenYellow,
					PeriodWhite = Te3Net.SimulationSettings.EpkPeriodWhite,
					ConfirmWindow = Te3Net.SimulationSettings.EpkConfirmWindow,
					RbHoldMax = Te3Net.SimulationSettings.EpkRbHoldMax,
					AntiHoldEnabled = Te3Net.SimulationSettings.EpkAntiHold,
					DisableOnCoast = Te3Net.SimulationSettings.EpkDisableOnCoast,
					SpeedSanctionEnabled = Te3Net.SimulationSettings.EpkSpeedSanction,
					SpeedSanctionLimit = Te3Net.SimulationSettings.EpkSanctionLimit,
					ShuntingDefault = Te3Net.SimulationSettings.EpkShuntingDefault
				};
			}

			return new EpkConfig
			{
				PeriodGreenYellow = 75,
				PeriodWhite = 75,
				ConfirmWindow = 7,
				RbHoldMax = 30,
				AntiHoldEnabled = true,
				DisableOnCoast = true,
				SpeedSanctionEnabled = true,
				SpeedSanctionLimit = 20,
				ShuntingDefault = false
			};
		}

		// Код огня: сперва провайдер сигналов (рефлексия к DVSignals),
		// при его отсутствии — знаки ограничения скорости, как в М62.
		// Продольная скорость кузова в км/ч без зависимости от масштаба
		// трансформа: car.GetForwardSpeed() делит на масштаб, а у префаба
		// ТЭ-3 он неединичный — даёт ≈0 при реальных 100+ км/ч.
		private float ForwardSpeedKmh()
		{
			if (car == null || car.rb == null || car.transform == null)
			{
				return 0f;
			}
			float ms = Vector3.Dot(car.rb.velocity, car.transform.forward);
			if (float.IsNaN(ms) || float.IsInfinity(ms))
			{
				return 0f;
			}
			return Mathf.Abs(ms) * 3.6f;
		}

		private int ResolveLampCode(out float signalDistance)
		{
			signalDistance = float.MaxValue;
			IAlsnLampProvider provider = AlsnLampRegistry.Provider;
			if (provider != null && provider.TryGetLampState(car, out AlsnTrackState state))
			{
				signalDistance = state.DistanceToLimitM;
				return ApplyObstacleOverride(state.LampCode, true);
			}
			if (SignBasedAlsnProvider.TryGetLampState(car, out state))
			{
				signalDistance = state.DistanceToLimitM;
				return ApplyObstacleOverride(state.LampCode, false);
			}
			return AlsnLampCode.White;
		}

		// Посторонний состав впереди (в пределах 400 м) — ЖЁЛТО-КРАСНЫЙ,
		// как в старом моде, но по ИСИ: занятый блок-участок = красный
		// путевой, а красный путевой в кабине — КЖ до проезда. Красный
		// (К) — только за проезд запрещающего.
		// Внешний (сигнальный) провайдер препятствие уже учёл сам — от той
		// же тележки и в ту же сторону, что и сигнал. Поверх его огня не
		// смотрим: его GetObstacleDistance от головы состава в чужой
		// кабине глядел бы назад и давал ложный огонь.
		private int ApplyObstacleOverride(int lampCode, bool fromExternalSource)
		{
			if (lampCode == AlsnLampCode.Red || fromExternalSource)
			{
				return lampCode;
			}
			float obstacle = TrackFollower.GetObstacleDistance(car, 400f);
			if (obstacle > 0f && obstacle < 400f)
			{
				return AlsnLampCode.YellowRed;
			}
			return lampCode;
		}

		// Фильтр против дребезга. Красный применяем сразу и без задержки,
		// остальные огни требуют удержания 0,4 с.
		private int Stabilize(int raw, float signalDistance, float dt)
		{
			if (raw == stableLampCode)
			{
				pendingLampCode = raw;
				pendingLampTimer = 0f;
				return stableLampCode;
			}
			if (raw != pendingLampCode)
			{
				pendingLampCode = raw;
				pendingLampTimer = 0f;
			}
			pendingLampTimer += dt;
			bool redNow = raw == AlsnLampCode.Red && signalDistance <= RedForcedDistanceM;
			bool redLeaving = raw != AlsnLampCode.Red;
			if ((redNow || redLeaving) || pendingLampTimer >= LampSwitchDelayS)
			{
				stableLampCode = raw;
			}
			return stableLampCode;
		}

		private void SetLampOutputs(int lampCode)
		{
			SetVal(LampPortIds[0], lampCode == AlsnLampCode.Green ? 1f : 0f);
			SetVal(LampPortIds[1], lampCode == AlsnLampCode.Yellow ? 1f : 0f);
			SetVal(LampPortIds[2], lampCode == AlsnLampCode.YellowRed ? 1f : 0f);
			SetVal(LampPortIds[3], lampCode == AlsnLampCode.Red ? 1f : 0f);
			SetVal(LampPortIds[4], lampCode == AlsnLampCode.White ? 1f : 0f);
		}

		// Все лампы одним значением: ЭПК выключен ключом — АЛСН погашен.
		private void SetAllLamps(float value)
		{
			for (int i = 0; i < LampPortIds.Length; i++)
			{
				SetVal(LampPortIds[i], value);
			}
		}

		// В лог пишем только при смене огня: иначе десять строк в секунду.
		private void LogLamp(int lampCode, int raw, float distance)
		{
			if (!TE3Log.Verbose)
			{
				return;
			}
			string name = LampName(lampCode);
			if (lampCode == lastLoggedLampCode)
			{
				return;
			}
			lastLoggedLampCode = lampCode;
			string dist = distance < float.MaxValue ? (distance / 1000f).ToString("F2") + " км" : "?";
			TE3Log.V("ALSN", "огонь=" + name
				+ (raw != lampCode ? " (сырой=" + LampName(raw) + ")" : "")
				+ " до сигнала=" + dist
				+ " провайдер=" + (AlsnLampRegistry.Provider != null ? "DVSignals" : "нет"));
		}

		public static string LampName(int code)
		{
			switch (code)
			{
				case AlsnLampCode.Green:
					return "ЗЕЛЁНЫЙ";
				case AlsnLampCode.Yellow:
					return "ЖЁЛТЫЙ";
				case AlsnLampCode.YellowRed:
					return "ЖЁЛТО-КРАСНЫЙ";
				case AlsnLampCode.Red:
					return "КРАСНЫЙ";
				case AlsnLampCode.White:
					return "БЕЛЫЙ";
				default:
					return "НЕИЗВЕСТНЫЙ(" + code + ")";
			}
		}
	}
}
