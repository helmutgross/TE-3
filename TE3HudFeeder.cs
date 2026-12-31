using System;
using System.Reflection;
using DV.HUD;
using DV.Simulation.Cars;
using DV.Utils;
using UnityEngine;

namespace TE3Logic
{

// Шапка прибора для HUD. Ванильный Indicator — абстрактный: он сам считает
// нормализованное значение по minValue/maxValue и рассылает события, а от нас
// требуется только ответить на OnValueSet. В M62 для этого сделан
// IndicatorFeed — ровно то же самое, только у них метка своя.
public class Te3HudIndicatorFeed : Indicator
{
	protected override void OnValueSet()
	{
	}
}

// Снимок всех данных для HUD. Собирается одним куском, чтобы feeder не знал
// ни про порты, ни про тепловую модель, ни про BrakeSystem.
public struct Te3HudValues
{
	public bool ready;
	public float speedKmh;
	public float engineRpm;
	public float tractionAmps;
	public float voltage;
	public float powerW;
	public float oilTempC;
	public float brakePipe;
	public float mainReservoir;
	public float brakeCylinder;
	public float sandPct;
	public float fuelPct;
	public float oilPct;
}

// HUD локомотива. Работает через штатный LocoHUDProvider: создаём объекты с
// Indicator, отдаём их провайдеру, а провайдер сам раздаёт значения в
// префабе HUD_TE3. Никаких своих UI-элементов — префаб и раскладка уже
// описаны в HUD_TE3 (VanillaHUDLayout).
//
// Набор приборов и шкалы повторяют M62: скорость, обороты, ток, напряжение,
// мощность, температура масла, ТМ, УР, ТЦ, песок, топливо, масло. Шкалы
// тока и напряжения подогнаны под ТЭ-3 (тяговый ток ~2.5 тА, напряжение
// генератора до 600 В), остальные взяты как в M62.
public class TE3HudFeeder
{
	private const float MIN_CHANGE = 0.01f;

	private readonly TrainCar car;
	private readonly TE3_395_Behavior behavior;

	private readonly GameObject root;

	private LocoIndicatorReader reader;

	private Te3HudIndicatorFeed speed;
	private Te3HudIndicatorFeed engineRpm;
	private Te3HudIndicatorFeed amps;
	private Te3HudIndicatorFeed voltage;
	private Te3HudIndicatorFeed availablePower;
	private Te3HudIndicatorFeed oilTemp;
	private Te3HudIndicatorFeed brakePipe;
	private Te3HudIndicatorFeed mainRes;
	private Te3HudIndicatorFeed brakeCylinder;
	private Te3HudIndicatorFeed sandLevel;
	private Te3HudIndicatorFeed fuelLevel;
	private Te3HudIndicatorFeed oilLevel;

	private bool subscribed;
	private LocoHUDProvider subscribedProvider;

	// Провайдер и его готовность кэшируем: раньше каждый кадр шли
	// SingletonBehaviour.Instance + GetComponent + чтение приватного поля
	// через рефлексию. Обновляем раз в полсекунды (та же каденция, что у
	// EnsureSubscribed) либо сразу, если ссылка протухла: пересборка HUD
	// подхватывается без ожидания таймера.
	private LocoHUDProvider cachedProvider;
	private bool cachedProviderReady;
	private float nextProviderCheckTime;
	private const float ProviderCheckInterval = 0.5f;

	private static FieldInfo electricsFuseOnField;
	private static FieldInfo locoControlsField;

	public TE3HudFeeder(TrainCar car, TE3_395_Behavior behavior)
	{
		this.car = car;
		this.behavior = behavior;
		root = new GameObject("TE3HudFeeder");
		if (car != null)
		{
			root.transform.SetParent(car.transform, worldPositionStays: false);
		}
	}

	public void Create()
	{
		if (reader != null)
		{
			return;
		}
		reader = root.AddComponent<LocoIndicatorReader>();
		// Шкалы берём из паспорта ТЭ-3, а не от M62.
		//   скорость   — до 160 км/ч с запасом над конструкционными 100;
		//   обороты    — до 1100 об/мин, это предел 2Д100, а не рабочие 850;
		//               при 900 стрелка упиралась бы в конец шкалы;
		//   ток        — до 3000 А, это генератор МПТ-99/47 при 2455 А
		//               длительно и около 2900 А при 3×815 А плюс батарея;
		//   напряжение — до 1000 В, генератор даёт до 820 В;
		//   мощность   — СУММА по секциям. Две секции дают 2 × 1472 = 2944 кВт,
		//               поэтому и 2600, и прежние 1400 кВт переполняли
		//               стрелку: предел берём 3200 кВт с запасом.
		//   масло      — до 150 °C, ТМ в норме 65..90.
		speed = MakeIndicator("speed", 0f, 160f);
		engineRpm = MakeIndicator("engineRpm", 0f, 1100f);
		amps = MakeIndicator("amps", 0f, 3000f);
		voltage = MakeIndicator("voltage", 0f, 1000f);
		availablePower = MakeIndicator("power", 0f, 3200000f);
		oilTemp = MakeIndicator("oilTemp", 0f, 150f);
		brakePipe = MakeIndicator("brakePipe", 0f, 7f);
		mainRes = MakeIndicator("mainRes", 0f, 10f);
		brakeCylinder = MakeIndicator("brakeCyl", 0f, 6f);
		sandLevel = MakeIndicator("sand", 0f, 100f);
		fuelLevel = MakeIndicator("fuel", 0f, 100f);
		oilLevel = MakeIndicator("oil", 0f, 100f);
		reader.speed = speed;
		reader.engineRpm = engineRpm;
		reader.amps = amps;
		reader.voltage = voltage;
		reader.availablePower = availablePower;
		reader.oilTemp = oilTemp;
		reader.brakePipe = brakePipe;
		reader.mainReservoir = mainRes;
		reader.brakeCylinder = brakeCylinder;
		reader.sand = sandLevel;
		reader.fuel = fuelLevel;
		reader.oil = oilLevel;
	}

	private Te3HudIndicatorFeed MakeIndicator(string name, float min, float max)
	{
		GameObject go = new GameObject("TE3Hud_" + name);
		go.transform.SetParent(root.transform, worldPositionStays: false);
		Te3HudIndicatorFeed feed = go.AddComponent<Te3HudIndicatorFeed>();
		feed.minValue = min;
		feed.maxValue = max;
		return feed;
	}

	public void EnsureSubscribed(bool want)
	{
		if (subscribed && (subscribedProvider == null
			|| (cachedProvider != null && cachedProvider != subscribedProvider)))
			Unsub();
		if (subscribed == want)
		{
			return;
		}
		if (want)
		{
			Sub();
		}
		else
		{
			Unsub();
		}
	}

	public void RefreshProvider()
	{
		cachedProvider = null;
		cachedProviderReady = false;
		nextProviderCheckTime = 0f;
	}

	public void ForcePush()
	{
		PushHudValues(true);
	}

	public void PushHudValues()
	{
		PushHudValues(false);
	}

		private void PushHudValues(bool force)
		{
			if (reader == null || behavior == null)
			{
				return;
			}
		Te3HudValues v = behavior.CollectHudValues();
		if (!v.ready)
		{
			return;
		}
		// Провайдер ещё не пересобрался под наш тепловоз: locoControls у
		// него null, и штатный обработчик роняет NullReferenceException на
		// каждом приборе по очереди — в логе это строки «прибор HUD ... не
		// принял значение». Записывать в этот момент бессмысленно: штатный
		// индикатор всё равно падает до того, как усвоит значение.
		//
		// Важно: просто пропускаем кадр, но НЕ отписываемся. Раньше при
		// первом отказе мы уходили в Unsub и ждали паузу, из-за чего ток и
		// напряжение молчали 3-25 секунд после каждой пересборки HUD. Как
		// только провайдер будет готов, первый же вызов догонит показания,
		// а отписываться не потребуется.
		LocoHUDProvider provider = ReadyProvider();
		if (provider == null || !subscribed || subscribedProvider != provider)
		{
			return;
		}

		SetVal(speed, v.speedKmh, force);
		SetVal(engineRpm, v.engineRpm, force);
		SetVal(amps, v.tractionAmps, force);
		SetVal(voltage, v.voltage, force);
		SetVal(availablePower, v.powerW, force);
		SetVal(oilTemp, v.oilTempC, force);
		if (car != null && car.brakeSystem != null)
		{
			SetVal(brakePipe, v.brakePipe, force);
			SetVal(mainRes, v.mainReservoir, force);
			SetVal(brakeCylinder, v.brakeCylinder, force);
		}
		SetVal(sandLevel, v.sandPct, force);
		SetVal(fuelLevel, v.fuelPct, force);
		SetVal(oilLevel, v.oilPct, force);
	}

	// Штатный обработчик DV разыменовывает locoControls без проверки. Пока
	// HUD не пересобран под наш тепловоз, locoControls у провайдера null,
	// и любое обновление прибора роняет его NullReferenceException — по
	// одному разу на прибор за кадр. Поэтому перед записью спрашиваем
	// провайдера, готов ли он, и при первом отказе отписываемся: молчащий
	// HUD лучше, чем тысячи ошибок в логе.
	// Как в M62Logic: значение пишем всегда, когда индикатор есть.
	//
	// Раньше здесь стояла проверка hudReady, и она молча гасила ток и
	// напряжение на 3-25 секунд после каждой пересборки HUD: провайдер
	// чистит свой список индикаторов, locoControls у него временно null,
	// и мы решали, что «показания не дойдут», отписывались и ждали
	// паузу. В M62 такого нет — M62HudFeeder.SetVal пишет безусловно,
	// и приборы не гаснут. Штатный обработчик сам падает в null, если
	// провайдер не готов, поэтому запись оборачиваем в try/catch.
	private void SetVal(Te3HudIndicatorFeed indicator, float value, bool force)
	{
		if (!cachedProviderReady || indicator == null)
		{
			return;
		}
		if (!force && Mathf.Abs(indicator.Value - value) <= MIN_CHANGE)
		{
			return;
		}
		try
		{
			indicator.Value = value;
		}
		catch (Exception e)
		{
			cachedProviderReady = false;
			nextProviderCheckTime = Time.time + ProviderCheckInterval;
			TE3Log.Write("HUD", "прибор HUD " + indicator.name
				+ " не принял значение: " + e.GetType().Name + " " + e.Message);
		}
	}


	private static LocoHUDProvider CurrentProvider()
	{
		HUDInterfacer interfacer = SingletonBehaviour<HUDInterfacer>.Instance;
		return interfacer != null ? interfacer.GetComponent<LocoHUDProvider>() : null;
	}

	// Провайдер, готовый принимать значения, либо null. Кэш обновляется
	// раз в полсекунды; протухшая (уничтоженная пересборкой HUD) ссылка
	// через оператор Unity даёт null — тогда резолвим сразу, не ждём.
	private LocoHUDProvider ReadyProvider()
	{
		if (cachedProvider == null || Time.time >= nextProviderCheckTime)
		{
			nextProviderCheckTime = Time.time + ProviderCheckInterval;
			cachedProvider = CurrentProvider();
			cachedProviderReady = cachedProvider != null && IsProviderReady(cachedProvider);
		}
		return cachedProviderReady ? cachedProvider : null;
	}

	private void Sub()
	{
		Create();
		try
		{
			LocoHUDProvider provider = CurrentProvider();
			if (provider == null)
			{
				return;
			}
			if (!IsProviderReady(provider))
			{
				return;
			}
			ForceElectricsOn(provider);
			provider.Sub(reader);
			subscribedProvider = provider;
			subscribed = true;
			TE3Log.Write("HUD", "HUD подключён: " + (car != null ? car.ID : "?"));
		}
		catch (Exception e)
		{
			subscribed = false;
			TE3Log.Write("HUD", "не удалось подключить HUD: " + e.GetType().Name + " " + e.Message);
		}
	}

	private void Unsub()
	{
		subscribed = false;
		var provider = subscribedProvider;
		subscribedProvider = null;
		if (reader == null)
		{
			return;
		}
		try
		{
			if (provider != null)
			{
				provider.Unsub(reader);
			}
		}
		catch (Exception)
		{
		}
	}

	public void Dispose()
	{
		Unsub();
		if (reader != null)
		{
			UnityEngine.Object.Destroy(root);
			reader = null;
		}
	}

	// LocoHUDProvider держит список приборов, и обращаться к нему раньше, чем
	// HUD пересобран под наш тепловоз, бессмысленно: locoControls ещё null.
	private static bool IsProviderReady(LocoHUDProvider provider)
	{
		if (locoControlsField == null)
		{
			locoControlsField = typeof(LocoHUDProvider).GetField("locoControls",
				BindingFlags.Instance | BindingFlags.NonPublic);
			if (locoControlsField == null)
			{
				// Не нашли поле — гадать о готовности нечем, но и ругаться
				// в лог каждый кадр тоже незачем. Считаем провайдер годным
				// и полагаемся на try/catch в SetVal.
				return true;
			}
		}
		object value = locoControlsField.GetValue(provider);
		if (value == null)
		{
			return false;
		}
		// locoControls — Unity-объект, а значит может быть уже уничтожен.
		// Обычная проверка на null такой случай не ловит, и обработчик
		// провайдера падает внутри.
		return !(value is UnityEngine.Object unityObject) || unityObject != null;
	}

	// Штатно цифры на HUD гаснут, когда выключен предохранитель электрики.
	// У ТЭ-3 предохранитель электрики — это общее управление, и из-за
	// показаний манометров при выключенном пуске гаснуть не должно: HUD у нас
	// диагностический, а не декоративный. Поэтому флаг ставим принудительно.
	private static void ForceElectricsOn(LocoHUDProvider provider)
	{
		if (electricsFuseOnField == null)
		{
			electricsFuseOnField = typeof(LocoHUDProvider).GetField("electricsFuseOn",
				BindingFlags.Instance | BindingFlags.NonPublic);
		}
		if (electricsFuseOnField == null)
		{
			return;
		}
		try
		{
			electricsFuseOnField.SetValue(provider, true);
		}
		catch (Exception)
		{
			// Флаг электрики — украшение цифр. Если провайдер в этот момент
			// пересобирается, ронять из-за него весь HUD незачем.
		}
	}
}
}
