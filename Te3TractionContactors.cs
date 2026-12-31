using System;
using System.Collections.Generic;
using DV.Simulation.Cars;
using LocoSim.Implementations;
using UnityEngine;

namespace TE3Logic
{
	// Контакторы кабины ТЭ-3: поворот якоря, дуга на поинте, лязг.
	//
	// Все контакторы работают на обеих секциях по своей логике.
	// Искры — с рандомной задержкой 0..50 мс после начала хода (как в
	// реальной жизни: дуга не проскакивает строго в момент касания).
	public class Te3TractionContactors : MonoBehaviour
	{
		private const string LogTag = "КОНТАКТОРЫ";

		private enum Trigger
		{
			Traction,
			Diesel1,
			Diesel2,
			FieldOP1,
			FieldOP2,
			LowOil,
			Slip1,
			Slip2,
			FuelPump,
			MachineControls,
			ObsheeControl
		}

		private sealed class Def
		{
			public string meshName;
			public Trigger trigger;
			public float closeDelay;
			public float openDelay;
			public float pitch;
			public float volume;
			public string soundKey;
			public int branchIndex = -1;
			public Vector3? openEuler;
			public Vector3? closedEuler;
			public float travelDeg = 20f;
		}

		private static readonly Def[] Defs =
		{
			new Def { meshName = "Cont_KV", trigger = Trigger.Traction, closeDelay = 0f, openDelay = 0f, pitch = 1.00f, volume = 1.00f, soundKey = "cont565Clip" },
			new Def { meshName = "Cont_VV", trigger = Trigger.Traction, closeDelay = 0.03f, openDelay = 0.03f, pitch = 0.96f, volume = 0.94f, soundKey = "cont565Clip" },
			new Def { meshName = "Cont_P1", trigger = Trigger.Traction, closeDelay = 0.12f, openDelay = 0.23f, pitch = 1.00f, volume = 1.00f, soundKey = "cont753Clip", branchIndex = 0 },
			new Def { meshName = "Cont_P2", trigger = Trigger.Traction, closeDelay = 0.17f, openDelay = 0.17f, pitch = 0.95f, volume = 0.93f, soundKey = "cont753Clip", branchIndex = 1 },
			new Def { meshName = "Cont_P3", trigger = Trigger.Traction, closeDelay = 0.23f, openDelay = 0.12f, pitch = 1.05f, volume = 0.97f, soundKey = "cont753Clip", branchIndex = 2 },
			new Def { meshName = "Cont_D1", trigger = Trigger.Diesel1, closeDelay = 0f, openDelay = 0f, pitch = 1.02f, volume = 1.00f, soundKey = "cont565Clip" },
			new Def { meshName = "Cont_D2", trigger = Trigger.Diesel2, closeDelay = 0.03f, openDelay = 0.03f, pitch = 0.98f, volume = 0.95f, soundKey = "cont565Clip" },
			new Def { meshName = "Cont_RP1", trigger = Trigger.FieldOP1, closeDelay = 0f, openDelay = 0f, pitch = 1.00f, volume = 1.00f, soundKey = "cont8601Clip" },
			new Def { meshName = "Cont_RP2", trigger = Trigger.FieldOP2, closeDelay = 0.03f, openDelay = 0.03f, pitch = 0.97f, volume = 0.96f, soundKey = "cont8601Clip" },
			new Def { meshName = "Cont_RU4", trigger = Trigger.LowOil, closeDelay = 0f, openDelay = 0f, pitch = 1.01f, volume = 0.98f, soundKey = "cont565Clip" },
			new Def { meshName = "Cont_Sh1", trigger = Trigger.FieldOP1, closeDelay = 0f, openDelay = 0f, pitch = 1.00f, volume = 1.00f, soundKey = "cont604Clip" },
			new Def { meshName = "Cont_Sh2", trigger = Trigger.FieldOP1, closeDelay = 0.02f, openDelay = 0.02f, pitch = 0.98f, volume = 0.97f, soundKey = "cont604Clip" },
			new Def { meshName = "Cont_Sh3", trigger = Trigger.FieldOP1, closeDelay = 0.04f, openDelay = 0.04f, pitch = 1.03f, volume = 1.01f, soundKey = "cont604Clip" },
			new Def { meshName = "Cont_Sh4", trigger = Trigger.FieldOP2, closeDelay = 0f, openDelay = 0f, pitch = 1.00f, volume = 1.00f, soundKey = "cont604Clip" },
			new Def { meshName = "Cont_Sh5", trigger = Trigger.FieldOP2, closeDelay = 0.02f, openDelay = 0.02f, pitch = 0.98f, volume = 0.97f, soundKey = "cont604Clip" },
			new Def { meshName = "Cont_Sh6", trigger = Trigger.FieldOP2, closeDelay = 0.04f, openDelay = 0.04f, pitch = 1.03f, volume = 1.01f, soundKey = "cont604Clip" },
			new Def { meshName = "Cont_RU7", trigger = Trigger.Slip1, closeDelay = 0f, openDelay = 0.05f, pitch = 1.00f, volume = 1.00f, soundKey = "cont565Clip", openEuler = new Vector3(-90f, 90f, 90f), travelDeg = -10f },
			new Def { meshName = "Cont_RU8", trigger = Trigger.Slip2, closeDelay = 0.1f, openDelay = 0f, pitch = 0.96f, volume = 0.94f, soundKey = "cont565Clip", openEuler = new Vector3(-90f, 90f, 90f), travelDeg = -10f },
			new Def { meshName = "Cont_KMN", trigger = Trigger.FuelPump, closeDelay = 0f, openDelay = 0f, pitch = 1.02f, volume = 1.00f, soundKey = "cont565Clip" },
			new Def { meshName = "Cont_RU1", trigger = Trigger.MachineControls, closeDelay = 0f, openDelay = 0f, pitch = 1.00f, volume = 1.00f, soundKey = "cont604Clip", openEuler = new Vector3(-90f, 0f, 180f), closedEuler = new Vector3(-110f, -90f, 270f) },
			new Def { meshName = "Cont_RU5", trigger = Trigger.ObsheeControl, closeDelay = 0f, openDelay = 0f, pitch = 0.98f, volume = 0.97f, soundKey = "cont604Clip", openEuler = new Vector3(-90f, 0f, 180f), closedEuler = new Vector3(-110f, -90f, 270f) },
		};

		private const float TravelDeg = 20f;
		private const float CloseTime = 0.2f;
		private const float OpenTime = 0.12f;
		private const float MaxSparkDelayS = 0.05f;

		private static readonly string[] DriverThrottlePortIds = { "throttle.EXT_IN" };
		private static readonly string[] ThrottleNotchPortIds = { "throttlePower.NOTCH" };
		private static readonly string[] DriverReverserPortIds =
			{ "reverser.Control_EXT_IN", "ext_reverser.EXT_IN", "reverser.EXT_IN" };
		private static readonly string[] EngineOnPortIds = { "de.ENGINE_ON" };
		private static readonly string[] ObsheePortIds = { "Upravlenie_Obshee.EXT_IN", "Upravlenie_Obshee" };
		private static readonly string[] MashinamiPortIds = { "Upravlenie_Mashinami.EXT_IN", "Upravlenie_Mashinami" };
		private static readonly string[] VozduhPortIds = { "Vozduh_Kontaktor.EXT_IN", "Vozduh_Kontaktor" };
		private const float MinAirPressureBar = 4.5f;

		private const float CloseFlashSeconds = 0.07f;
		private const float OpenFlashBaseSeconds = 0.06f;
		private const float OpenFlashLoadSeconds = 0.14f;
		private const float FlashSizeM = 0.00625f;
		private const float FlashLightRangeM = 0.03f;
		private const float FlashLightPeak = 0.2f;
		private static readonly Color ArcVertex = new Color(0.55f, 0.65f, 1f, 1f);

		private const float SoundMaxDistance = 3f;
		private const float RetryInterval = 2f;
		private const float SlipThreshold1 = 0.15f;
		private const float SlipThreshold2 = 0.3f;
		private const float LowOilThresholdBar = 0.7f;
		private const int LowOilNotch = 10;

		private sealed class Contactor
		{
			public Transform root;
			public Quaternion openRot = Quaternion.identity;
			public Quaternion closedRot = Quaternion.identity;
			public float t01;
			public bool appliedTarget;
			public float moveAt = -1f;
			public bool moving;
			public float sparkDelay = -1f;
			public bool sparkIsClose;
			public AudioSource sound;
			public GameObject flashGo;
			public Mesh flashMesh;
			public Color[] flashColors;
			public Light flashLight;
			public float flashLeft;
			public float flashTotal = 1f;
			public float flashPeak = 1f;
		}

		private TrainCar car;
		private readonly Contactor[] contactors = new Contactor[Defs.Length];
		private FastPort driverThrottlePort;
		private FastPort throttleNotchPort;
		private FastPort reverserPort;
		private FastPort engineOnPort;
		private FastPort partnerEngineOnPort;
		private FastPort obsheePort;
		private FastPort mashinamiPort;
		private FastPort vozduhPort;
		private bool portsProbed;
		private bool ready;
		private float nextTry;
		private float lastControlLogS = -100f;
		private bool lastPowerSummary;

		private static Texture2D arcTexture;
		// Модель ступеней поля и кран 395 кэшируем: раньше они создавались заново
		// на каждый вызов и каждый кадр — мусор для GC.
		private readonly TractionModel fieldModel = new TractionModel();
		private TE3_395_Behavior cachedValve;
		private bool valveSearched;

		public static void Attach(TrainCar car)
		{
			if (car != null && car.GetComponent<Te3TractionContactors>() == null)
			{
				car.gameObject.AddComponent<Te3TractionContactors>();
			}
		}

		// Кран секции берём один раз: приборы для контакторов из него же.
		private TE3_395_Behavior Valve()
		{
			if (!valveSearched)
			{
				valveSearched = true;
				cachedValve = car != null ? car.GetComponent<TE3_395_Behavior>() : null;
			}
			return cachedValve;
		}

		private void Awake()
		{
			car = GetComponent<TrainCar>();
			TractionModel m = fieldModel;
			for (int i = 0; i < contactors.Length; i++)
			{
				contactors[i] = new Contactor();
			}
		}

		private void Update()
		{
			if (car == null)
			{
				return;
			}
			if (car.loadedInterior == null)
			{
				ready = false;
				return;
			}
			float now = Time.time;
			if (!ready)
			{
				if (now < nextTry)
				{
					return;
				}
				nextTry = now + RetryInterval;
				TrySetup();
				return;
			}
			if (!portsProbed)
			{
				ProbePorts();
			}
			bool traction = ReadTractionCommand();
			bool diesel1 = ReadEngineOn(true);
			bool diesel2 = ReadEngineOn(false);
			// Если MU-кабель разъединён и секция одна, двигателя партнёра не
			// существует — не блокируем систему тяги его отсутствием.
			if (!diesel2 && Te3Sections.SectionCount(car) <= 1)
			{
				diesel2 = true;
			}
			bool op1 = ReadFieldMode() == FieldMode.OP1;
			bool op2 = ReadFieldMode() == FieldMode.OP2;
			bool lowOil = ReadNotch() >= LowOilNotch && ReadOilPressure() < LowOilThresholdBar;
			float slip = ReadSlip();
			bool slip1 = slip > SlipThreshold1;
			bool slip2 = slip > SlipThreshold2;
			bool fuelPump = ReadFuelPump();
			bool machineControls = ReadSwitch(mashinamiPort);
			bool obsheeControl = ReadSwitch(obsheePort);
			// Питание цепей меняется рычагами, а не таймером: строка «по таймеру»
			// раз в секунду на КАЖДУЮ секцию забивала консоль и файл (на
			// двухсекционном ТЭ-3 — вдвое). Пишем только при реальном
			// изменении и только в файл.
			bool powerSummary = obsheeControl && machineControls;
			if (powerSummary != lastPowerSummary)
			{
				lastPowerSummary = powerSummary;
				TE3Log.WriteFile(LogTag, "питание: общее="
					+ (obsheePort != null ? obsheePort.Get().ToString("F2") : "<нет>")
					+ " машинами="
					+ (mashinamiPort != null ? mashinamiPort.Get().ToString("F2") : "<нет>")
					+ " → RU5=" + (obsheeControl ? "ВКЛ" : "выкл")
					+ " RU1=" + (machineControls ? "ВКЛ" : "выкл"));
			}
			for (int i = 0; i < contactors.Length; i++)
			{
				bool target = TargetFor(Defs[i], traction, diesel1, diesel2,
					op1, op2, lowOil, slip1, slip2, fuelPump,
					machineControls, obsheeControl, i);
				DriveContactor(contactors[i], i, target, now);
			}
		}

		private bool TargetFor(Def def, bool traction, bool diesel1,
			bool diesel2, bool op1, bool op2, bool lowOil, bool slip1,
			bool slip2, bool fuelPump, bool machineControls, bool obsheeControl,
			int index)
		{
			switch (def.trigger)
			{
				case Trigger.Diesel1:
					return diesel1;
				case Trigger.Diesel2:
					return diesel2;
				case Trigger.FieldOP1:
					return op1;
				case Trigger.FieldOP2:
					return op2;
				case Trigger.LowOil:
					return lowOil;
				case Trigger.Slip1:
					return slip1;
				case Trigger.Slip2:
					return slip2;
				case Trigger.FuelPump:
					return fuelPump;
				case Trigger.MachineControls:
					return machineControls;
				case Trigger.ObsheeControl:
					return obsheeControl && machineControls;
					default:
						return traction;
			}
		}

		private bool ReadTractionCommand()
		{
			if (ReadNotch() < 1)
			{
				return false;
			}
			float rev = 0.5f;
			if (reverserPort != null)
			{
				try
				{
					rev = reverserPort.Get();
				}
				catch (Exception)
				{
				}
			}
			return rev >= 0.75f || rev <= 0.25f;
		}

		private int ReadNotch()
		{
			try
			{
				if (driverThrottlePort != null)
				{
					return Mathf.RoundToInt(driverThrottlePort.Get() * 16f);
				}
				if (throttleNotchPort != null)
				{
					return Mathf.RoundToInt(throttleNotchPort.Get() * 2f);
				}
			}
			catch (Exception)
			{
			}
			return 0;
		}

		private bool ReadEngineOn(bool leading)
		{
			FastPort port = leading ? engineOnPort : partnerEngineOnPort;
			if (port == null)
			{
				return false;
			}
			try
			{
				return port.Get() > 0.5f;
			}
			catch (Exception)
			{
				return false;
			}
		}

		private FieldMode currentFieldMode = FieldMode.PP;
		private FastPort wheelSpeedPort;
		private FastPort totalAmpsPort;

		private FieldMode ReadFieldMode()
		{
			try
			{
				if (wheelSpeedPort == null)
				{
					SimPortReader.TryGet(car, "traction.WHEEL_SPEED_KMH_EXT_IN",
						out wheelSpeedPort);
					if (wheelSpeedPort == null)
					{
						return currentFieldMode;
					}
				}
				float kmh = Mathf.Abs(wheelSpeedPort.Get());
				TractionModel m = fieldModel;
				currentFieldMode = m.FieldModeForSpeed(kmh, currentFieldMode);
				return currentFieldMode;
			}
			catch (Exception)
			{
				return currentFieldMode;
			}
		}

		private float ReadOilPressure()
		{
			try
			{
				TE3_395_Behavior b = Valve();
				if (b != null)
				{
					return b.SectionOilPressureBar;
				}
			}
			catch (Exception)
			{
			}
			return 99f;
		}

		private float ReadSlip()
		{
			try
			{
				return Te3LoadLampSystem.ReadWheelslip(car);
			}
			catch (Exception)
			{
				return 0f;
			}
		}

		private static bool ReadSwitch(FastPort port)
		{
			if (port == null)
			{
				return false;
			}
			try
			{
				return port.Get() > 0.5f;
			}
			catch (Exception)
			{
				return false;
			}
		}

		private bool ReadFuelPump()
		{
			try
			{
				TE3_395_Behavior b = Valve();
				if (b != null)
				{
					return b.SectionFuelPumpOn;
				}
			}
			catch (Exception)
			{
			}
			return false;
		}

		private void ProbePorts()
		{
			portsProbed = true;
			SimPortReader.TryGet(car, DriverThrottlePortIds[0], out driverThrottlePort);
			SimPortReader.TryGet(car, ThrottleNotchPortIds[0], out throttleNotchPort);
			for (int i = 0; i < DriverReverserPortIds.Length; i++)
			{
				FastPort found;
				if (SimPortReader.TryGet(car, DriverReverserPortIds[i], out found)
					&& found != null)
				{
					reverserPort = found;
					break;
				}
			}
			SimPortReader.TryGet(car, EngineOnPortIds[0], out engineOnPort);
			SimPortReader.TryGet(car, ObsheePortIds[0], out obsheePort);
			SimPortReader.TryGet(car, MashinamiPortIds[0], out mashinamiPort);
			SimPortReader.TryGet(car, VozduhPortIds[0], out vozduhPort);
			SimPortReader.TryGet(car, "tm.TOTAL_AMPS", out totalAmpsPort);
			TrainCar partner = Te3Sections.Partner(car);
			if (partner != null && partner != car)
			{
				SimPortReader.TryGet(partner, EngineOnPortIds[0], out partnerEngineOnPort);
			}
		}



		private void TrySetup()
		{
			Transform[] all = car.loadedInterior.GetComponentsInChildren<Transform>(true);
			for (int i = 0; i < contactors.Length; i++)
			{
				if (contactors[i].root != null)
				{
					continue;
				}
				Transform root = FindByName(all, Defs[i].meshName);
				if (root == null)
				{
					continue;
				}
				Contactor c = contactors[i];
				c.root = root;
				if (Defs[i].openEuler.HasValue)
				{
					c.openRot = Quaternion.Euler(Defs[i].openEuler.Value);
				}
				else
				{
					c.openRot = root.localRotation;
				}
				if (Defs[i].closedEuler.HasValue)
				{
					c.closedRot = Quaternion.Euler(Defs[i].closedEuler.Value);
				}
				else if (Defs[i].openEuler.HasValue)
				{
					c.closedRot = c.openRot
						* Quaternion.AngleAxis(Defs[i].travelDeg, Vector3.right);
				}
				else
				{
					c.closedRot = c.openRot
						* Quaternion.AngleAxis(Defs[i].travelDeg, Vector3.right);
				}
				Transform point = root.childCount > 0 ? root.GetChild(0) : root;
				BuildFlash(c, point);
				c.sound = root.gameObject.AddComponent<AudioSource>();
				c.sound.spatialBlend = 1f;
				c.sound.minDistance = 0.3f;
				c.sound.maxDistance = SoundMaxDistance;
				c.sound.volume = 1f;
				c.sound.loop = false;
				c.sound.priority = 128;
				c.sound.pitch = Defs[i].pitch;
			}
			for (int i = 0; i < contactors.Length; i++)
			{
				if (contactors[i].root == null)
				{
					TE3Log.Write(LogTag, "не все контакторы найдены, ждём интерьер");
					return;
				}
			}
			bool traction = ReadTractionCommand();
			bool diesel1 = ReadEngineOn(true);
			bool diesel2 = ReadEngineOn(false);
			// Если MU-кабель разъединён и секция одна, двигателя партнёра не
			// существует — не блокируем систему тяги его отсутствием.
			if (!diesel2 && Te3Sections.SectionCount(car) <= 1)
			{
				diesel2 = true;
			}
			bool op1 = ReadFieldMode() == FieldMode.OP1;
			bool op2 = ReadFieldMode() == FieldMode.OP2;
			bool lowOil = ReadNotch() >= LowOilNotch && ReadOilPressure() < LowOilThresholdBar;
			float slip = ReadSlip();
			bool slip1 = slip > SlipThreshold1;
			bool slip2 = slip > SlipThreshold2;
			bool fuelPump = ReadFuelPump();
			bool machineControls = ReadSwitch(mashinamiPort);
			bool obsheeControl = ReadSwitch(obsheePort);
			for (int i = 0; i < contactors.Length; i++)
			{
				Contactor c = contactors[i];
				bool target = TargetFor(Defs[i], traction, diesel1, diesel2,
					op1, op2, lowOil, slip1, slip2, fuelPump,
					machineControls, obsheeControl, i);
				c.appliedTarget = target;
				c.t01 = target ? 1f : 0f;
				c.moveAt = -1f;
				c.moving = false;
				ApplyPose(c);
			}
			ready = true;
			TE3Log.Write(LogTag, "контакторы найдены (" + Defs.Length
				+ "), старт [тяга=" + (traction ? "да" : "нет")
				+ " диз1=" + (diesel1 ? "да" : "нет")
				+ " диз2=" + (diesel2 ? "да" : "нет")
				+ " поле=" + ReadFieldMode() + "]");
		}

		private static Transform FindByName(Transform[] all, string name)
		{
			for (int i = 0; i < all.Length; i++)
			{
				if (all[i] != null && string.Equals(all[i].name, name,
					StringComparison.OrdinalIgnoreCase))
				{
					return all[i];
				}
			}
			return null;
		}

		private static void BuildFlash(Contactor c, Transform point)
		{
			GameObject go = new GameObject("ArcFlash");
			go.transform.SetParent(point, false);
			go.transform.localPosition = Vector3.zero;
			go.transform.localRotation = Quaternion.identity;
			MeshFilter filter = go.AddComponent<MeshFilter>();
			Mesh mesh = BuildCrossMesh(FlashSizeM);
			Color[] colors = new Color[mesh.vertexCount];
			for (int v = 0; v < colors.Length; v++)
			{
				colors[v] = new Color(0f, 0f, 0f, 0f);
			}
			mesh.colors = colors;
			filter.sharedMesh = mesh;
			c.flashMesh = mesh;
			c.flashColors = colors;
			MeshRenderer renderer = go.AddComponent<MeshRenderer>();
			renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
			renderer.receiveShadows = false;
			Material mat = new Material(FindAdditiveShader());
			mat.mainTexture = ArcTexture();
			SetTint(mat, Color.white);
			renderer.material = mat;
			Light light = go.AddComponent<Light>();
			light.type = LightType.Point;
			light.color = new Color(0.62f, 0.72f, 1f);
			light.range = FlashLightRangeM;
			light.intensity = 0f;
			c.flashLight = light;
			go.SetActive(false);
			c.flashGo = go;
		}

		private static UnityEngine.Shader FindAdditiveShader()
		{
			string[] names =
			{
				"Particles/Additive",
				"Legacy Shaders/Particles/Additive",
				"Sprites/Default",
				"Unlit/Color"
			};
			for (int i = 0; i < names.Length; i++)
			{
				UnityEngine.Shader shader = Shader.Find(names[i]);
				if (shader != null)
				{
					return shader;
				}
			}
			return null;
		}

		private static void SetTint(Material mat, Color tint)
		{
			if (mat == null)
			{
				return;
			}
			try
			{
				if (mat.HasProperty("_TintColor"))
				{
					mat.SetColor("_TintColor", tint);
				}
				if (mat.HasProperty("_Color"))
				{
					mat.SetColor("_Color", tint);
				}
			}
			catch (Exception)
			{
			}
		}

		private static Texture2D ArcTexture()
		{
			if (arcTexture != null)
			{
				return arcTexture;
			}
			int size = 64;
			Texture2D tex = new Texture2D(size, size, TextureFormat.ARGB32, false);
			Vector2 center = new Vector2((size - 1) * 0.5f, (size - 1) * 0.5f);
			for (int y = 0; y < size; y++)
			{
				for (int x = 0; x < size; x++)
				{
					float d = Vector2.Distance(new Vector2(x, y), center)
						/ (size * 0.5f);
					float core = Mathf.Clamp01(1f - d * 3f);
					float halo = Mathf.Clamp01(1f - d * 1.4f) * 0.3f;
					float a = Mathf.Clamp01(core + halo);
					tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
				}
			}
			tex.Apply();
			arcTexture = tex;
			return tex;
		}

		private static Mesh BuildCrossMesh(float size)
		{
			float h = size * 0.5f;
			Vector3[] verts =
			{
				new Vector3(-h, -h, 0f), new Vector3(h, -h, 0f),
				new Vector3(h, h, 0f), new Vector3(-h, h, 0f),
				new Vector3(0f, -h, -h), new Vector3(0f, h, -h),
				new Vector3(0f, h, h), new Vector3(0f, -h, h)
			};
			Vector2[] uv =
			{
				new Vector2(0f, 0f), new Vector2(1f, 0f),
				new Vector2(1f, 1f), new Vector2(0f, 1f),
				new Vector2(0f, 0f), new Vector2(0f, 1f),
				new Vector2(1f, 1f), new Vector2(1f, 0f)
			};
			int[] tris = { 0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6 };
			Mesh mesh = new Mesh();
			mesh.vertices = verts;
			mesh.uv = uv;
			mesh.triangles = tris;
			mesh.RecalculateNormals();
			return mesh;
		}

		private void DriveContactor(Contactor c, int index, bool target, float now)
		{
			if (c.root == null)
			{
				return;
			}
			Def def = Defs[index];
			if (target != c.appliedTarget)
			{
				c.appliedTarget = target;
				c.moveAt = now + (target ? def.closeDelay : def.openDelay);
				TE3Log.Write(LogTag, def.meshName + ": цель=" + (target ? "ВКЛ" : "выкл") + " задержка=" + c.moveAt.ToString("F2"));
			}
			float goalT = target ? 1f : 0f;
			if (c.moveAt >= 0f && now >= c.moveAt && Math.Abs(c.t01 - goalT) > 0.0005f)
			{
				if (!c.moving)
				{
					c.moving = true;
					// Рандомная задержка искры: дуга проскакивает не
					// строго в момент касания, а с разбросом 0..50 мс.
					c.sparkDelay = UnityEngine.Random.value * MaxSparkDelayS;
					c.sparkIsClose = target;
					if (!target)
					{
						PlayClick(c, index);
					}
				}
				float speed = 1f / (target ? CloseTime : OpenTime);
				c.t01 = Mathf.MoveTowards(c.t01, goalT, speed * Time.deltaTime);
				ApplyPose(c);
				if (Math.Abs(c.t01 - goalT) <= 0.0005f)
				{
					c.moving = false;
					c.moveAt = -1f;
				}
			}
			if (c.sparkDelay >= 0f)
			{
				c.sparkDelay -= Time.deltaTime;
				if (c.sparkDelay < 0f)
				{
					if (c.sparkIsClose)
					{
						PlayClack(c, index);
						FireCloseFlash(c);

					}
					else
					{
						FireOpenFlash(c, index);
					}
					c.sparkDelay = -1f;
				}
			}
			UpdateFlash(c);
		}

		private void ApplyPose(Contactor c)
		{
			c.root.localRotation = Quaternion.Slerp(c.openRot, c.closedRot, c.t01);
		}

		private void FireCloseFlash(Contactor c)
		{
			StartFlash(c, CloseFlashSeconds, 0.35f);
		}

		private void FireOpenFlash(Contactor c, int index)
		{
			StartFlash(c, OpenFlashBaseSeconds + OpenFlashLoadSeconds * 0.5f, 0.5f);
		}

		private static void StartFlash(Contactor c, float seconds, float peak)
		{
			if (c.flashGo == null)
			{
				return;
			}
			c.flashTotal = Math.Max(0.01f, seconds);
			c.flashLeft = c.flashTotal;
			c.flashPeak = Mathf.Clamp01(peak);
			c.flashGo.SetActive(true);
		}

		private void UpdateFlash(Contactor c)
		{
			if (c.flashGo == null || !c.flashGo.activeSelf)
			{
				return;
			}
			c.flashLeft -= Time.deltaTime;
			if (c.flashLeft <= 0f)
			{
				c.flashGo.SetActive(false);
				if (c.flashLight != null)
				{
					c.flashLight.intensity = 0f;
				}
				return;
			}
			float k = c.flashLeft / c.flashTotal;
			float env = k * k;
			if (c.flashMesh != null && c.flashColors != null)
			{
				float r = ArcVertex.r * env * c.flashPeak;
				float g = ArcVertex.g * env * c.flashPeak;
				float b = ArcVertex.b * env * c.flashPeak;
				for (int v = 0; v < c.flashColors.Length; v++)
				{
					c.flashColors[v].r = r;
					c.flashColors[v].g = g;
					c.flashColors[v].b = b;
					c.flashColors[v].a = 1f;
				}
				c.flashMesh.colors = c.flashColors;
			}
			if (c.flashLight != null)
			{
				c.flashLight.intensity = env * c.flashPeak * FlashLightPeak;
			}
		}

		private void PlayClack(Contactor c, int index)
		{
			PlayClip(c, index, Defs[index].volume);
		}

		private void PlayClick(Contactor c, int index)
		{
			PlayClip(c, index, Defs[index].volume * 0.8f);
		}

		private void PlayClip(Contactor c, int index, float volumeScale)
		{
			string key = Defs[index].soundKey;
			AudioClip clip;
			try
			{
				if (key == "cont565Clip")
				{
					clip = TE3AudioManager.cont565Clip;
				}
				else if (key == "cont8601Clip")
				{
					clip = TE3AudioManager.cont8601Clip;
				}
				else
				{
					clip = TE3AudioManager.cont604Clip;
				}
			}
			catch (Exception)
			{
				clip = null;
			}
			if (clip == null || c.sound == null)
			{
				return;
			}
			float vol = 1f;
			try
			{
				if (Main.Settings != null)
				{
					vol = Main.Settings.SoundVolume;
				}
			}
			catch (Exception)
			{
			}
			try
			{
				c.sound.PlayOneShot(clip, Mathf.Clamp(vol, 0f, 3f)
					* Mathf.Clamp(volumeScale, 0f, 1f));
			}
			catch (Exception)
			{
			}
		}

		// -------- Публичная диагностика для Te3TractionDiagnostics --------

		public string DiagGetContactorStates()
		{
			var parts = new List<string>();
			for (int i = 0; i < Defs.Length; i++)
			{
				if (i >= contactors.Length)
				{
					break;
				}
				var c = contactors[i];
				if (c == null || c.root == null)
				{
					continue;
				}
				string state = c.appliedTarget ? "ВКЛ" : "выкл";
				parts.Add(Defs[i].meshName + "=" + state);
			}
			return parts.Count > 0 ? string.Join(",", parts) : "нет";
		}
	}
}
