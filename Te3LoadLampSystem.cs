using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using DV.Wheels;
using UnityEngine;

namespace TE3Logic
{
	// Лампы щитка ТЭ-3:
	//   ZN1, ZN2 — «сброс нагрузки» секций 1 и 2 (красные),
	//   Diz2     — работа дизеля соседней секции (зелёная).
	//
	// Цвета задаём сами через IndicatorEmission, как в AlsnSystem: штатные
	// индикаторы белые, а яркостью занимается LampControl. Логика состояния
	// считается здесь же (порты ZN1/ZN2/Diz2 .EXT_IN питает эта секция).
	//
	// Секции нумеруем по порядку MU-группы: секция 1 — головная (у неё нет
	// вагона впереди по кабелю), секция 2 — вторая. Нумерация не зависит от
	// того, в какой кабине сидит машинист, поэтому лампы не «перекидываются»
	// при переходе между секциями.
	public class Te3LoadLampSystem : MonoBehaviour
	{
		private const float UpdateIntervalS = 0.15f;
		private const float MinReleaseDelayS = 0.10f;
		private const float MaxReleaseDelayS = 0.55f;

		private static readonly ConditionalWeakTable<TrainCar, LampRelease> releaseBySection =
			new ConditionalWeakTable<TrainCar, LampRelease>();

		private sealed class LampRelease
		{
			private bool requested;
			private float delay;
			private float? releaseAt;

			public LampRelease() { }

			public bool IsLit(bool tractionRequested, bool fault, float now)
			{
				if (!tractionRequested)
				{
					requested = false;
					releaseAt = null;
					return fault;
				}
				if (!requested)
				{
					requested = true;
					delay = UnityEngine.Random.Range(MinReleaseDelayS, MaxReleaseDelayS);
				}
				if (fault)
				{
					releaseAt = null;
					return true;
				}
				if (!releaseAt.HasValue)
					releaseAt = now + delay;
				return now < releaseAt.Value;
			}

			public static void Stagger(LampRelease first, LampRelease second, float now)
			{
				if (!(first.releaseAt > now) || !(second.releaseAt > now))
					return;

				var early = first.releaseAt <= second.releaseAt ? first : second;
				var late = early == first ? second : first;
				late.releaseAt = Mathf.Max(late.releaseAt.Value, early.releaseAt.Value + UpdateIntervalS + 0.02f);
			}
		}

		// Секция «тянет», если есть сила тяги ИЛИ ток ИЛИ возбуждение.
		private const float PullForceMinN = 2000f;
		private const float PullCurrentMinA = 40f;
		private const float PullVoltageMinV = 30f;
		// Признак собранной цепи по мощности: на позиции контроллера
		// генератор отдаёт сотни кВт, поэтому 50 кВт — safe порог.
		private const float PullPowerMinW = 50000f;
		// Пробуксовка (0..1) и удержание лампы, чтобы короткий срыв был виден.
		private const float SlipThreshold = 0.15f;
		private const float SlipHoldS = 0.6f;

		private const float EmissionBoost = 1.25f;
		private const float GlareBoost = 0.5f;
		// Рассеивание лампы должно быть маленьким: свет только вокруг самой
		// лампы, без заливки полпульта. Поэтому режем и коэффициент, и саму
		// величину света/радиуса жёстким потолком — иначе у ламп с большим
		// заводским Light он всё равно засвечивал бы кабину.
		private const float LightIntensityBoost = 0.25f;
		private const float LightRangeBoost = 0.15f;
		private const float MaxLightIntensity = 0.4f;
		private const float MaxLightRange = 0.5f;

		private static readonly Dictionary<string, Color> LampColors =
			new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
			{
				{ "ZN1", new Color(1.00f, 0.06f, 0.03f) },
				{ "ZN2", new Color(1.00f, 0.06f, 0.03f) },
				{ "Diz2", new Color(0.10f, 1.00f, 0.25f) }
			};

		private static MethodInfo onValueSetMethod;

		private TrainCar car;
		private bool interiorEventHooked;
		private bool lampColorsApplied;
		private float lastUpdate;

		private FastPort zn1Port;
		private FastPort zn2Port;
		private FastPort diz2Port;
		private bool portsReady;
		private bool missingLogged;

		private float slipHold1;
		private float slipHold2;

		private float lastLoggedState = -1f;

		private void Start()
		{
			car = GetComponent<TrainCar>();
			if (car != null && !interiorEventHooked)
			{
				car.InteriorLoaded += OnInteriorLoaded;
				interiorEventHooked = true;
			}
			ApplyLampColors();
		}

		private void OnInteriorLoaded(GameObject interior)
		{
			lampColorsApplied = false;
			ApplyLampColors();
		}

		private void OnDestroy()
		{
			if (car != null && interiorEventHooked)
			{
				car.InteriorLoaded -= OnInteriorLoaded;
				interiorEventHooked = false;
			}
		}

		private void Update()
		{
			if (car == null)
			{
				return;
			}
			lastUpdate += Time.deltaTime;
			if (lastUpdate < UpdateIntervalS)
			{
				return;
			}
			float dt = lastUpdate;
			lastUpdate = 0f;
			RunLogic(dt);
		}

		private void RunLogic(float dt)
		{
			// Лампы щитка считаем ВСЕГДА, в том числе в мультиплеере на
			// клиенте. Лампа живёт в своей кабине и смотрит на локальный sim,
			// а физику любезно ведёт хост. Раньше расчёт был только у хоста,
			// и в MP клиент так и оставался с лампами из спауна: лампа сброса
			// нагрузки горела всегда (проверено в игре 04.12.2026 — в логе
			// не было ни одной строки ЛАМПЫ ZN1=…, так как идёт гейт IsAuthority).
			// Запись в порт лампы — это картинка в кабине, а не физика:
			// сетевое значение при необходимости её просто перекроет.
			if (!portsReady)
			{
				ResolvePorts();
				if (!portsReady)
				{
					return;
				}
			}
			TE3_395_Behavior self = car.GetComponent<TE3_395_Behavior>();
			if (self == null || !self.SectionReady)
			{
				return;
			}

			// Секция 1 — та, в которую вставлена рукоятка блокировки 367
			// (по ней же выбирается ведущая кабина). Если рукоятки нигде нет —
			// откатываемся к порядку MU-группы (головная = первая).
			List<TrainCar> group = Te3Sections.Group(car);
			if (Te3LocomotivePairs.TryGetPair(car, out _, out Guid partnerId))
				group.RemoveAll(member => member != car && Te3LocomotivePairs.SectionId(member) != partnerId);
			TrainCar car1 = null;
			for (int i = 0; i < group.Count; i++)
			{
				if (DetachableHandle.CutoutHandleInstalled(group[i]))
				{
					car1 = group[i];
					break;
				}
			}
			if (car1 == null)
			{
				car1 = group.Count > 0 ? group[0] : car;
			}
			TrainCar car2 = null;
			for (int i = 0; i < group.Count; i++)
			{
				if (group[i] != car1)
				{
					car2 = group[i];
					break;
				}
			}
			car1Name = car1 != null ? Te3Sections.Name(car1) + "#" + car1.GetInstanceID() : null;
			car2Name = car2 != null ? Te3Sections.Name(car2) + "#" + car2.GetInstanceID() : null;

			float slip1 = ReadWheelslip(car1);
			if (slip1 > SlipThreshold)
			{
				slipHold1 = SlipHoldS;
			}
			else
			{
				slipHold1 = Mathf.Max(0f, slipHold1 - dt);
			}
			float slip2 = car2 != null ? ReadWheelslip(car2) : 0f;
			if (slip2 > SlipThreshold)
			{
				slipHold2 = SlipHoldS;
			}
			else
			{
				slipHold2 = Mathf.Max(0f, slipHold2 - dt);
			}

			string why1 = "";
			string why2 = "";
			bool fault1 = ComputeSectionFault(car1, out why1) || slipHold1 > 0f;
			bool fault2 = car2 != null
				&& (ComputeSectionFault(car2, out why2) || slipHold2 > 0f);
			if (fault1 && fault2 && releaseBySection.TryGetValue(car1, out var release1)
				&& releaseBySection.TryGetValue(car2, out var release2))
				LampRelease.Stagger(release1, release2, Time.time);

			// Diz2 — дизель соседней секции (для панели этой секции).
			TrainCar neighbour = car == car1 ? car2 : car1;
			bool neighbourEngine = false;
			if (neighbour != null)
			{
				TE3_395_Behavior nb = neighbour.GetComponent<TE3_395_Behavior>();
				neighbourEngine = nb != null && nb.SectionEngineOn;
			}

			zn1Port.Set(fault1 ? 1f : 0f);
			zn2Port.Set(fault2 ? 1f : 0f);
			diz2Port.Set(neighbourEngine ? 1f : 0f);
			LogState(self, fault1, fault2, neighbourEngine, why1, why2);
		}

		// Омники влияют на лампу при попытке собрать тягу.
		// Перегрев сохраняет свою индикацию до снятия защиты.
		private bool ComputeSectionFault(TrainCar carS, out string why)
		{
			why = "";
			TE3_395_Behavior bS = carS.GetComponent<TE3_395_Behavior>();
			if (bS == null || !bS.SectionReady)
			{
				return false;
			}
			bool throttle = bS.SectionThrottleEngaged;
			float myF = Mathf.Abs(bS.SectionWheelForceN);

			float currentA = bS.SectionGeneratorCurrentA;
			float voltageV = bS.SectionGeneratorVoltageV;
			// Мощность секции: своя модель либо (при выключенной тяге)
			// фактический выход генератора. Живой признак того, что цепь
			// собрана, — со штатной цепью сила на колёсах у нас нулевая.
			float powerW = Mathf.Abs(bS.SectionPowerW);

			bool circuitBuilt = myF >= PullForceMinN
				|| currentA >= PullCurrentMinA
				|| voltageV >= PullVoltageMinV
				|| powerW >= PullPowerMinW;
			bool loadFault = throttle && !circuitBuilt;
			bool overheat = bS.SectionThermalLoadCutout || bS.SectionTmOverheatFuseOff;
			int cutouts = FieldSteps.CountCutouts(carS);
			bool cutoutFault = throttle && cutouts >= 2;
			if (TE3Log.Verbose)
			{
				why = "F=" + myF.ToString("F0") + "Н I=" + currentA.ToString("F0")
					+ "А U=" + voltageV.ToString("F0") + "В P=" + powerW.ToString("F0")
					+ "Вт тр=" + (throttle ? "1" : "0")
					+ " омники_откл=" + cutouts
					+ (loadFault ? " НЕТТОКА" : "")
					+ (overheat ? " ПЕРЕГРЕВ" : "");
			}
			return releaseBySection.GetOrCreateValue(carS).IsLit(
				throttle, loadFault || overheat || cutoutFault, Time.time);
		}

		public static float ReadWheelslip(TrainCar c)
		{
			if (c == null)
			{
				return 0f;
			}
			AdhesionController ac = c.adhesionController;
			if (ac == null)
			{
				return 0f;
			}
			float slip = ac.wheelSlide;
			if (slip <= 0f && ac.wheelslipController.IsSome(out WheelslipController wc))
			{
				slip = wc.wheelslip;
			}
			return slip;
		}

		private void ResolvePorts()
		{
			if (!TryResolve("ZN1.EXT_IN", out zn1Port)
				|| !TryResolve("ZN2.EXT_IN", out zn2Port)
				|| !TryResolve("Diz2.EXT_IN", out diz2Port))
			{
				if (!missingLogged)
				{
					missingLogged = true;
					TE3Log.Write("ЛАМПЫ", "порты ламп ZN1/ZN2/Diz2 ещё не в sim: "
						+ Te3Sections.Name(car));
				}
				return;
			}
			portsReady = true;
			TE3Log.Write("ЛАМПЫ", "порты ламп найдены: ZN1/ZN2/Diz2, секция="
				+ Te3Sections.Name(car));
		}

		private bool TryResolve(string id, out FastPort port)
		{
			return SimPortReader.TryGet(car, id, out port) && port != null;
		}

		private void LogState(TE3_395_Behavior self, bool fault1, bool fault2, bool diz,
			string why1, string why2)
		{
			if (!TE3Log.Verbose)
			{
				return;
			}
			float packed = (fault1 ? 1f : 0f) + (fault2 ? 2f : 0f) + (diz ? 4f : 0f);
			if (packed == lastLoggedState && Time.time < nextWhyLog)
			{
				return;
			}
			lastLoggedState = packed;
			// Причины дублируем раз в 5 с: без них непонятно, почему лампа
			// горит (нет тока, перегрев, буксование), а это и есть «лампа
			// сброса нагрузки не гаснет».
			if (Time.time >= nextWhyLog)
			{
				nextWhyLog = Time.time + 5f;
			}
			TE3Log.V("ЛАМПЫ", "ZN1=" + (fault1 ? "ВКЛ" : "выкл")
				+ " ZN2=" + (fault2 ? "ВКЛ" : "выкл")
				+ " Diz2=" + (diz ? "ВКЛ" : "выкл")
				+ " v=" + self.SectionSpeedKmh.ToString("F1") + "км/ч"
				+ " F1=" + self.SectionWheelForceN.ToString("F0")
				+ " [" + (car1Name != null ? car1Name : "?") + ": " + why1 + "]"
				+ " [" + (car2Name != null ? car2Name : "?") + ": " + why2 + "]"
				+ " | секция=" + Te3Sections.Name(car));
		}

		private float nextWhyLog;
		private string car1Name;
		private string car2Name;

		// ------------------------------------------------------------------
		// Эмиссия ламп (как в AlsnSystem)
		// ------------------------------------------------------------------

		private void ApplyLampColors()
		{
			if (lampColorsApplied || car == null || car.loadedInterior == null)
			{
				return;
			}
			if (onValueSetMethod == null)
			{
				onValueSetMethod = typeof(IndicatorEmission).GetMethod("OnValueSet",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			string report = "";
			foreach (KeyValuePair<string, Color> pair in LampColors)
			{
				Transform lamp = FindByName(car.loadedInterior.transform, pair.Key);
				if (lamp == null)
				{
					report += pair.Key + "=нет ";
					continue;
				}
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
					if (indicator.glareRenderer != null)
					{
						indicator.glareColor = HDR(pair.Value, GlareBoost);
					}
					Light light = indicator.emissionLight;
					if (light != null)
					{
						ApplyLight(light, pair.Value);
					}
					if (onValueSetMethod != null)
					{
						onValueSetMethod.Invoke(indicator, null);
					}
					painted++;
				}
				Light[] lights = lamp.GetComponentsInChildren<Light>(true);
				foreach (Light extra in lights)
				{
					if (extra == null || extra.color != Color.white)
					{
						continue;
					}
					ApplyLight(extra, pair.Value);
				}
				report += pair.Key + "=" + painted + " ";
			}
			lampColorsApplied = true;
			TE3Log.Write("ЛАМПЫ", "цвета ламп: " + report + " | секция=" + Te3Sections.Name(car));
		}

		private static Color HDR(Color color, float boost)
		{
			return new Color(color.r * boost, color.g * boost, color.b * boost, 1f);
		}

		// Цвет и маленькое рассеивание точечного света лампы. Интенсивность
		// и радиус ограничены потолком, чтобы лампа не заливала кабину.
		private static void ApplyLight(Light light, Color color)
		{
			light.color = color;
			light.intensity = Mathf.Min(
				Mathf.Max(light.intensity, 1f) * LightIntensityBoost, MaxLightIntensity);
			light.range = Mathf.Min(
				Mathf.Max(light.range, 1f) * LightRangeBoost, MaxLightRange);
		}

		private static Transform FindByName(Transform root, string name)
		{
			if (root == null)
			{
				return null;
			}
			foreach (Transform child in root)
			{
				if (string.Equals(child.name, name, StringComparison.OrdinalIgnoreCase))
				{
					return child;
				}
				Transform found = FindByName(child, name);
				if (found != null)
				{
					return found;
				}
			}
			return null;
		}
	}
}
