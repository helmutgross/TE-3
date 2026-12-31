using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace TE3Logic
{
	// Видимые лучи прожектора и буферных огней — кодом, без пересборки бандла.
	//
	// Луч ванилы — игровой VLB.VolumetricLightBeam (процедурный конус вдоль
	// +Z объекта, меш генерируется сам, шейдер уже в сборке игры).
	// Структура ламп ТЭ-3 (из префаба):
	//   BuffFrontR/Spot Light, BuffFrontL/Spot Light (1),
	//   BuffRearR/Spot Light, BuffRearL/Spot Light (1) — буферные, 10 м;
	//   HeadLightFull/Spot Light — прожектор, 203 м.
	//
	// Разворот луча НЕ копируем со спота, а строим явно: горизонталь
	// наружу от центра секции + наклон вниз (прожектор 1.5°, буферные 4°).
	// Так луч всегда бьёт куда надо, даже если спот в префабе развёрнут.
	// Вкл/выкл — за тумблерными портами (BuffFrontR.EXT_IN и т.д.,
	// прожектор — headlightsControlFront.EXT_IN), яркость — за погодой
	// WeatherDriver.GetVolumetricness (в тумане видно).
	// Если в префабе появится штатная обвязка [headlights] с игровым
	// HeadlightBeamController — свои лучи не строим, чтобы не двоило.
	public class Te3HeadlightBeams : MonoBehaviour
	{
		private const float MinSpotRange = 8f;
		private const float HeadlightRange = 50f;
		private const float TickIntervalS = 0.25f;
		private const float CullDistanceM = 700f;
		private const float PortRetryS = 2f;
		private const float PortGraceS = 15f;

		private const float HeadTiltDownDeg = 3f;
		private const float BufferTiltDownDeg = 7f;

		// Длина конуса прожектора — 70 м по эталону DE2 (дамп полей его
		// луча: fallOffEnd=70). Наши 203 м давали стену до горизонта:
		// конус втрое длиннее эталонного. Угол оставляем свой (со спота),
		// дальность самого света (203 м) не трогаем — короче только конус.
		private const float HeadBeamLength = 70f;

		// Ночной порог видимости: даже в ясную ночь включённый луч чуть
		// виден (как у ванилы), в ноль не гаснет. Днём порога нет.
		// effectiveVol = max(vol, NightFloor) — только ночью и только
		// когда тумблер включён.
		private const float NightFloor = 0.06f;
		private const float NightStartHour = 20f;
		private const float NightEndHour = 5f;

		// Максимумы яркости (при volumetricness=1) — по эталону ванильного
		// DE2 из CCL (именно с ним сравниваем в кадре): прожектор — High
		// (0.20/0.03), буферные — Low (0.10/0.01). Прошлые DE6-шные 0.42
		// давали вдвое более яркое ядро — отсюда стена вместо луча.
		private const float HeadInside = 0.20f;
		private const float HeadOutside = 0.03f;
		private const float HeadGlare = 0.8f;
		private const float BufferInside = 0.10f;
		private const float BufferOutside = 0.01f;
		private const float BufferGlare = 0.3f;

		private sealed class BeamEntry
		{
			public Light spot;
			public Component beam;
			public GameObject beamGo;
			public string tag;
			public float maxInside;
			public float maxOutside;
			public bool wasOn;
			public float lastIn = -1f;
			public float lastOut = -1f;
			public string[] portCandidates;
			public float portThreshold;
			public FastPort port;
			public string portId;
			public float birthTime;
		}

		private static Type vlbType;
		private static bool vlbResolved;
		private static Type gameBeamControllerType;
		private static bool gameBeamControllerResolved;
		private static Type weatherType;
		private static MethodInfo volumetricnessMethod;
		private static UnityEngine.Object weatherInstance;
		private static bool weatherResolved;
		private static float weatherNextRetry;
		// Эталонный луч ванильного локомотива: дамп всех полей компонента
	// и его спота. Поставьте рядом DE2/DE6 с включёнными фарами — через
	// ~30 секунд в лог упадут все значения для точного копирования.
	private void DumpReferenceBeam()
	{
		if (!ResolveVlbType())
		{
			return;
		}
		try
		{
			TrainCar[] cars = UnityEngine.Object.FindObjectsOfType<TrainCar>();
			// Два прохода: сначала именованные локомотивы, потом любой вагон.
			for (int pass = 0; pass < 2 && !referenceDumped; pass++)
			{
				for (int i = 0; i < cars.Length; i++)
				{
					TrainCar other = cars[i];
					if (other == null || other == car)
					{
						continue;
					}
					string otherName = other.gameObject.name;
					bool isLoco = otherName.IndexOf("DE2", StringComparison.OrdinalIgnoreCase) >= 0
						|| otherName.IndexOf("DE6", StringComparison.OrdinalIgnoreCase) >= 0
						|| otherName.IndexOf("S282", StringComparison.OrdinalIgnoreCase) >= 0
						|| otherName.IndexOf("DM3", StringComparison.OrdinalIgnoreCase) >= 0
						|| otherName.IndexOf("DH4", StringComparison.OrdinalIgnoreCase) >= 0
						|| otherName.IndexOf("BE2", StringComparison.OrdinalIgnoreCase) >= 0
						|| otherName.IndexOf("S060", StringComparison.OrdinalIgnoreCase) >= 0;
					if ((pass == 0) != isLoco)
					{
						continue;
					}
					Component[] vlbs = other.GetComponentsInChildren(vlbType, true);
					for (int j = 0; j < vlbs.Length; j++)
					{
						Component beam = vlbs[j];
						if (beam == null)
						{
							continue;
						}
				DumpBeamFields(other, beam);
				DumpBeamTree("ЭТАЛОН " + otherName + "/" + beam.gameObject.name, beam.gameObject);
				referenceDumped = true;
				return;
					}
				}
			}
		}
		catch (Exception ex)
		{
			TE3Log.Write("СВЕТ", "ЭТАЛОН: ошибка поиска: " + ex.Message);
		}
	}

	private void DumpBeamFields(TrainCar other, Component beam)
	{
		string carName = other != null ? other.gameObject.name : "?";
		string beamName = beam.gameObject.name;
		TE3Log.Write("СВЕТ", "ЭТАЛОН: вагон=" + carName + " объект=" + beamName);
		try
		{
			FieldInfo[] fields = vlbType.GetFields(
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			for (int i = 0; i < fields.Length; i++)
			{
				FieldInfo field = fields[i];
				if (field == null || field.Name == "m_INTERNAL_DynamicOcclusionMode")
				{
					continue;
				}
				object value = null;
				try
				{
					value = field.GetValue(beam);
				}
				catch (Exception)
				{
				}
				TE3Log.Write("СВЕТ", "ЭТАЛОН: " + field.FieldType.Name + " " + field.Name
					+ " = " + ValueToString(value));
			}
		}
		catch (Exception ex)
		{
			TE3Log.Write("СВЕТ", "ЭТАЛОН: ошибка дампа: " + ex.Message);
		}
		try
		{
			Light light = beam.GetComponent<Light>();
			if (light != null)
			{
				TE3Log.Write("СВЕТ", "ЭТАЛОН: спот type=" + light.type
					+ " range=" + light.range.ToString("F1")
					+ " angle=" + light.spotAngle.ToString("F1")
					+ " intensity=" + light.intensity.ToString("F1")
					+ " color=" + light.color.r.ToString("F2") + "/"
					+ light.color.g.ToString("F2") + "/" + light.color.b.ToString("F2")
					+ " enabled=" + light.enabled
					+ " goActive=" + light.gameObject.activeInHierarchy);
			}
			else
			{
				TE3Log.Write("СВЕТ", "ЭТАЛОН: спота на объекте луча нет");
			}
		}
		catch (Exception ex)
		{
			TE3Log.Write("СВЕТ", "ЭТАЛОН: ошибка спота: " + ex.Message);
		}
	}

	private static string ValueToString(object value)
	{
		if (value == null)
		{
			return "null";
		}
		if (value is Color)
		{
			Color color = (Color)value;
			return color.r.ToString("F3") + "/" + color.g.ToString("F3")
				+ "/" + color.b.ToString("F3") + "/" + color.a.ToString("F3");
		}
		if (value is Vector3)
		{
			Vector3 vector = (Vector3)value;
			return vector.x.ToString("F3") + "/" + vector.y.ToString("F3")
				+ "/" + vector.z.ToString("F3");
		}
		if (value is Vector2)
		{
			Vector2 vector = (Vector2)value;
			return vector.x.ToString("F3") + "/" + vector.y.ToString("F3");
		}
		if (value is Gradient)
		{
			return "(градиент)";
		}
		return value.ToString();
	}
		private static bool weatherFallbackLogged;

	private TrainCar car;
	private readonly List<BeamEntry> beams = new List<BeamEntry>();
	private float tickTimer;
	private float portRetryTimer;
	private float referenceRetryTimer;
	private static bool referenceDumped;

		public static void Attach(TrainCar target)
		{
			if (target == null || target.GetComponent<Te3HeadlightBeams>() != null)
			{
				return;
			}
			target.gameObject.AddComponent<Te3HeadlightBeams>();
		}

		private void Start()
		{
			car = GetComponent<TrainCar>();
			StartCoroutine(BindRoutine());
		}

		private IEnumerator BindRoutine()
		{
			int tries = 0;
			while (beams.Count == 0 && tries < 40)
			{
				tries++;
				TryBind();
				if (beams.Count == 0)
				{
					yield return new WaitForSeconds(0.5f);
				}
			}
		TE3Log.Write("СВЕТ", "лучей привязано: " + beams.Count
			+ " | секция=" + Te3Sections.Name(car));
		Main.BootLog("СВЕТ: лучей привязано " + beams.Count
			+ " | секция=" + Te3Sections.Name(car));
		// Чужие статики гасим сразу и повторяем раз в 30 секунд: префабные
		// прокси могли подтянуться позже привязки.
		SweepStrayBeams();
		straySweepTimer = 0f;
		}

		private void TryBind()
		{
			if (!ResolveVlbType() || car == null)
			{
				return;
			}
			// Штатная обвязка уже есть — уступаем ей, дубли не строим.
			if (HasGameBeamController())
			{
				TE3Log.Write("СВЕТ", "найден штатный HeadlightBeamController —"
					+ " свои лучи не строю | секция=" + Te3Sections.Name(car));
				return;
			}
			Transform interiorRoot = car.loadedInterior != null
				? car.loadedInterior.transform
				: null;
			Light[] lights = GetComponentsInChildren<Light>(true);
			for (int i = 0; i < lights.Length; i++)
			{
				Light spot = lights[i];
				if (spot == null || spot.type != LightType.Spot)
				{
					continue;
				}
				if (spot.range < MinSpotRange)
				{
					continue;
				}
				if (interiorRoot != null && spot.transform.IsChildOf(interiorRoot))
				{
					continue;
				}
				bool already = false;
				for (int b = 0; b < beams.Count; b++)
				{
					if (beams[b] != null && beams[b].spot == spot)
					{
						already = true;
						break;
					}
				}
				if (already)
				{
					continue;
				}
				BeamEntry entry = BuildBeam(spot);
				if (entry != null)
				{
					beams.Add(entry);
				}
			}
		}

		// Игровой контроллер лучей из штатной цепочки [headlights].
		private bool HasGameBeamController()
		{
			if (!gameBeamControllerResolved)
			{
				gameBeamControllerResolved = true;
				try
				{
					gameBeamControllerType = Type.GetType(
						"HeadlightBeamController, Assembly-CSharp");
				}
				catch (Exception)
				{
				}
			}
			if (gameBeamControllerType == null || car == null)
			{
				return false;
			}
			try
			{
				Component[] found = car.GetComponentsInChildren(gameBeamControllerType, true);
				return found != null && found.Length > 0;
			}
			catch (Exception)
			{
				return false;
			}
		}

	private BeamEntry BuildBeam(Light spot)
	{
		bool head = spot.range >= HeadlightRange;
		// Имя лампы ищем вверх по родителям: сам спот часто лежит в
		// безымянной группе Emiss, а Front/Rear/Buff — уровнем выше.
		string anchorName = LampRootName(spot.transform);
		string tag = anchorName + "/" + spot.gameObject.name;

		GameObject beamGo = new GameObject("TE3Beam_" + anchorName);
		// Родитель — КОРЕНЬ вагона (масштаб 1), а не объект лампы: лампы
		// в префабе лежат под группами с масштабом ×100 (сантиметры),
		// и луч-потомок такой группы вырастал в 100 раз (границы 6 км
		// вместо 70 м). Позицию и ориентацию задаём мировыми — от лампы
		// берётся только точка, масштаб всегда единичный (метры VLB).
		beamGo.transform.SetParent(car.transform, false);
		beamGo.transform.position = spot.transform.position;
		beamGo.transform.localScale = Vector3.one;
		// Наведение явное (см. AimRotation), поворот спота не копируем.
		beamGo.transform.rotation = AimRotation(beamGo.transform.position, head);

		Component beam = beamGo.AddComponent(vlbType);
		if (beam == null)
		{
			UnityEngine.Object.Destroy(beamGo);
			return null;
		}
		ownBeams.Add(beam);
			float maxInside;
			float maxOutside;
			float glare;
			if (head)
			{
				maxInside = HeadInside;
				maxOutside = HeadOutside;
				glare = HeadGlare;
			}
			else
			{
				maxInside = BufferInside;
				maxOutside = BufferOutside;
				glare = BufferGlare;
			}
		try
		{
			// Все параметры — явными числами со спота: рядом источника
			// нет, режимам "взять с источника" брать не с чего.
			// Остальное — один в один с эталона DE2 (дамп ЭТАЛОН).
			SetField(beam, "colorFromLight", false);
			SetField(beam, "color", spot.color);
			SetField(beam, "intensityFromLight", false);
			SetField(beam, "intensityModeAdvanced", true);
			SetField(beam, "spotAngleFromLight", false);
			SetField(beam, "spotAngle", spot.spotAngle);
			SetField(beam, "coneRadiusStart", 0.1f);
			SetField(beam, "fallOffEndFromLight", false);
			SetField(beam, "fallOffEnd", head ? HeadBeamLength : spot.range);
			SetField(beam, "fallOffStart", 0f);
			SetField(beam, "attenuationCustomBlending", 0.5f);
			SetField(beam, "depthBlendDistance", 2f);
			SetField(beam, "cameraClippingDistance", 0.5f);
			SetField(beam, "geomCap", true);
			SetField(beam, "glareFrontal", glare);
			SetField(beam, "glareBehind", 1f);
			SetField(beam, "fresnelPow", 10f);
			SetField(beam, "skewingLocalForwardDirection", new Vector3(0f, 0f, 1f));
			SetField(beam, "tiltFactor", new Vector2(0f, 0f));
			// Перечисления — по именам из дампа эталона DE2: числовые
			// значения по умолчанию у свежего компонента могут отличаться
			// (например, тип меша), и конус тогда не строится вообще.
			SetEnumField(beam, "colorMode", "Flat");
			SetEnumField(beam, "blendingMode", "Additive");
			SetEnumField(beam, "dimensions", "Dim3D");
			SetEnumField(beam, "geomMeshType", "Shared");
			SetEnumField(beam, "shaderAccuracy", "Fast");
			SetEnumField(beam, "noiseMode", "Disabled");
			SetEnumField(beam, "attenuationEquation", "Quadratic");
			SetField(beam, "_FadeOutBegin", 150f);
			SetField(beam, "_FadeOutEnd", 300f);
			// Стартуем с нулевой яркости: первое слово за тиком, а не за
			// конструкционными максимумами (иначе вспышка на первых кадрах).
			SetField(beam, "intensityInside", 0f);
			SetField(beam, "intensityOutside", 0f);
		}
			catch (Exception ex)
			{
				TE3Log.Write("СВЕТ", "не задались поля луча: " + ex.Message);
				UnityEngine.Object.Destroy(beamGo);
				return null;
			}
			TE3Log.Write("СВЕТ", "луч создан: " + tag
				+ " дальность=" + spot.range.ToString("F0")
				+ " угол=" + spot.spotAngle.ToString("F1")
				+ " max=" + maxInside.ToString("F2") + "/" + maxOutside.ToString("F3")
				+ " вперёд=" + Vec(beamGo.transform.forward)
				+ " проверка: inside=" + GetField(beam, "intensityInside", -1f).ToString("F2")
				+ " angle=" + GetField(beam, "spotAngle", -1f).ToString("F1")
				+ " fallEnd=" + GetField(beam, "fallOffEnd", -1f).ToString("F0"));
			BeamEntry entry = new BeamEntry();
			entry.spot = spot;
			entry.beam = beam;
			entry.beamGo = beamGo;
			entry.tag = tag;
			entry.maxInside = Mathf.Max(0f, maxInside);
			entry.maxOutside = Mathf.Max(0f, maxOutside);
			entry.birthTime = Time.time;
			MapTumblerPort(entry, head, anchorName);
			return entry;
		}

		// Имя лампы для портов и тегов: вверх от спота до первого имени
	// с Front/Rear/HeadLight/Buff (сам спот обычно в группе Emiss).
	private static string LampRootName(Transform spot)
	{
		Transform cur = spot != null ? spot.parent : null;
		string fallback = cur != null ? cur.name : (spot != null ? spot.name : "?");
		int depth = 0;
		while (cur != null && depth < 5)
		{
			string n = cur.name;
			if (n.IndexOf("Front", StringComparison.OrdinalIgnoreCase) >= 0
				|| n.IndexOf("Rear", StringComparison.OrdinalIgnoreCase) >= 0
				|| n.IndexOf("HeadLight", StringComparison.OrdinalIgnoreCase) >= 0
				|| n.IndexOf("Buff", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return n;
			}
			cur = cur.parent;
			depth++;
		}
		return fallback;
	}
		// Мировая ориентация ставится напрямую, поворот спота не участвует.
		// Наведение луча: горизонталь наружу от центра секции + наклон вниз.
	// Мировая ориентация ставится напрямую, поворот спота не участвует.
	private Quaternion AimRotation(Vector3 worldPos, bool head)
		{
			Vector3 outward = worldPos - car.transform.position;
			outward.y = 0f;
			if (outward.sqrMagnitude < 0.25f)
			{
				outward = car.transform.forward;
				outward.y = 0f;
			}
			outward.Normalize();
			float tilt = (head ? HeadTiltDownDeg : BufferTiltDownDeg) * Mathf.Deg2Rad;
			Vector3 forward = outward * Mathf.Cos(tilt) + Vector3.down * Mathf.Sin(tilt);
			forward.Normalize();
			return Quaternion.LookRotation(forward, Vector3.up);
		}

		private static string Vec(Vector3 v)
		{
			return v.x.ToString("F2") + "/" + v.y.ToString("F2") + "/" + v.z.ToString("F2");
		}

	// Привязка огня к порту ЕГО ЖЕ ЛАМПЫ: луч читает тот же вход,
	// что и меш линзы (LampControl.INPUT), а не тумблер напрямую.
	// Тогда рассинхрон исключён построением: линза темная — её INPUT
	// ниже порога — луча нет. Кандидаты по порядку:
	//   буферные: BuffFrontR -> BuffFrontRLamp.INPUT, запасные —
	//     BuffFrontR.EXT_IN, headlightsControlFront.EXT_IN;
	//   прожектор: headlightsFLamp.INPUT, запасной —
	//     headlightsControlFront.EXT_IN (зад — Rear-варианты).
	// Порог единый бинарный 0.5 — как у штатных LampControl локомотива.
	private static void MapTumblerPort(BeamEntry entry, bool head, string anchorName)
	{
		bool front = anchorName.IndexOf("Front", StringComparison.OrdinalIgnoreCase) >= 0;
		bool rear = anchorName.IndexOf("Rear", StringComparison.OrdinalIgnoreCase) >= 0;
		bool isFront = front || (!front && !rear);
		string side = isFront ? "Front" : "Rear";
		entry.portThreshold = 0.5f;
		List<string> candidates = new List<string>(3);
		if (head)
		{
			candidates.Add(isFront ? "headlightsFLamp.INPUT" : "headlightsRLamp.INPUT");
			candidates.Add("headlightsControl" + side + ".EXT_IN");
		}
		else
		{
			candidates.Add(anchorName + "Lamp.INPUT");
			candidates.Add(anchorName + ".EXT_IN");
			if (front || rear)
			{
				candidates.Add("headlightsControl" + (front ? "Front" : "Rear") + ".EXT_IN");
			}
		}
		entry.portCandidates = candidates.ToArray();
	}

		private bool ResolvePort(BeamEntry entry)
		{
			if (entry.port != null)
			{
				return true;
			}
			if (entry.portCandidates == null || car == null)
			{
				return false;
			}
			for (int i = 0; i < entry.portCandidates.Length; i++)
			{
				try
				{
					FastPort port;
					if (SimPortReader.TryGet(car, entry.portCandidates[i], out port) && port != null)
					{
						entry.port = port;
						entry.portId = entry.portCandidates[i];
						TE3Log.Write("СВЕТ", entry.tag
							+ " тумблерный порт=" + entry.portId);
						return true;
					}
				}
				catch (Exception)
				{
				}
			}
			return false;
		}

		// Без этого лучи, созданные кодом (TE3Beam_*),
		// оставались в сцене навсегда ‘ даже после
		// выгрузки интерьера они висели в мире.
		private void OnDestroy()
		{
			for (int i = 0; i < beams.Count; i++)
			{
				if (beams[i] != null && beams[i].beamGo != null)
				{
					UnityEngine.Object.Destroy(beams[i].beamGo);
				}
			}
			beams.Clear();
			ownBeams.Clear();
		}

		private void Update()
		{
			if (beams.Count == 0)
			{
				// После перезагрузки кабины споты новые:
				// BindRoutine завершился, повторной
				// привязки не было — лучи новых
				// ламп не появлялись.
				if (rebindTimer <= 0f)
				{
					rebindTimer = 5f;
					TryRebind();
				}
				else
				{
					rebindTimer -= Time.deltaTime;
				}
				return;
			}
			tickTimer += Time.deltaTime;
			if (tickTimer < TickIntervalS)
			{
				return;
			}
			tickTimer = 0f;
			TickBeams();
		}

		private float rebindTimer;

		// Повторная привязка после перезагрузки кабины.
		private void TryRebind()
		{
			if (car == null || car.loadedInterior == null)
			{
				return;
			}
			StartCoroutine(BindRoutine());
		}

		private void TickBeams()
		{
			Camera cam = null;
			try
			{
				cam = PlayerManager.ActiveCamera;
			}
			catch (Exception)
			{
			}
			Vector3 camPos = cam != null ? cam.transform.position : Vector3.zero;
			float cullSqr = CullDistanceM * CullDistanceM;
		portRetryTimer += TickIntervalS;
		bool retryPorts = portRetryTimer >= PortRetryS;
		if (retryPorts)
		{
			portRetryTimer = 0f;
		}
		// Чужие статики могли появиться позже (догрузка префаба):
		// повторяем зачистку раз в 30 секунд.
		straySweepTimer += TickIntervalS;
		if (straySweepTimer >= 30f)
		{
			straySweepTimer = 0f;
			SweepStrayBeams();
		}
		// Статус погоды раз в минуту (для калибровки ночи/тумана).
		weatherStatusTimer += TickIntervalS;
		if (weatherStatusTimer >= 60f)
		{
			weatherStatusTimer = 0f;
			if (TE3Log.Verbose && car != null)
			{
				float hourNow = -1f;
				float hourNowValue;
				if (Te3WeatherTime.TryHours(out hourNowValue))
				{
					hourNow = hourNowValue;
				}
				float volNow = GetVolumetricness(car.transform.position);
				TE3Log.Write("СВЕТ", "погода: vol=" + volNow.ToString("F2")
					+ " час=" + (hourNow < 0f ? "?" : hourNow.ToString("F1"))
					+ " ночь=" + IsNight());
			}
		}
		// Эталон: раз в 30 секунд ищем чужой тепловоз с лучами (DE2/DE6)
		// и дампим ВСЕ поля его луча и спота — чтобы скопировать один в один.
		if (!referenceDumped)
		{
			referenceRetryTimer += TickIntervalS;
			if (referenceRetryTimer >= 30f)
			{
				referenceRetryTimer = 0f;
				DumpReferenceBeam();
			}
		}
			for (int i = 0; i < beams.Count; i++)
			{
				BeamEntry entry = beams[i];
				if (entry == null || entry.spot == null || entry.beam == null || entry.beamGo == null)
				{
					continue;
				}
				if (retryPorts && entry.port == null)
				{
					ResolvePort(entry);
				}
				// Тумблерный порт — истина. Пока порт резолвится (первые
				// секунды после спавна), луч держим выключенным: сырое
				// состояние спота на старте врёт и даёт залп. Запасной путь
				// по споту — только если порта нет вообще или сим не отдал
				// его за grace-период.
				bool spotAlive = entry.spot.enabled && entry.spot.gameObject.activeInHierarchy;
				bool switchedOn;
				float portValue = float.NaN;
				if (entry.port != null)
				{
					try
					{
						portValue = entry.port.Get();
					}
					catch (Exception)
					{
					}
					switchedOn = portValue > entry.portThreshold;
				}
				else if (entry.portCandidates == null || Time.time - entry.birthTime > PortGraceS)
				{
					switchedOn = spotAlive;
				}
				else
				{
					switchedOn = false;
				}
			bool culled = cam != null
				&& (entry.beamGo.transform.position - camPos).sqrMagnitude > cullSqr;
			float vol = switchedOn && !culled ? GetVolumetricness(entry.beamGo.transform.position) : 0f;
			// Ночной порог: в ясную ночь луч не гаснет в ноль (как у ванилы).
			if (switchedOn && !culled && vol < NightFloor && IsNight())
			{
				vol = NightFloor;
			}
			bool on = vol > 0.001f;
			// Видимость — ТОЛЬКО яркостями, компонент не трогаем никогда:
			// fade-корутина VLB безусловно включает renderer, когда ей
			// положено, и с выключенным компонентом не борется никто —
			// кроме неё. Выкл = обе интенсивности в ноль (как у ванилы).
			float wantIn = on ? entry.maxInside * vol : 0f;
			float wantOut = on ? entry.maxOutside * vol : 0f;
			try
			{
				if (wantIn != entry.lastIn || wantOut != entry.lastOut)
				{
					entry.lastIn = wantIn;
					entry.lastOut = wantOut;
					SetField(entry.beam, "intensityInside", wantIn);
					SetField(entry.beam, "intensityOutside", wantOut);
					PushBeamUpdate(entry.beam);
				}
			}
			catch (Exception)
			{
			}
			if (on != entry.wasOn)
			{
				entry.wasOn = on;
				string src = entry.port != null
					? "порт " + entry.portId + "=" + (float.IsNaN(portValue) ? "?" : portValue.ToString("F2"))
					: "спот enabled=" + entry.spot.enabled + " goActive=" + entry.spot.gameObject.activeInHierarchy;
				TE3Log.Write("СВЕТ", entry.tag
					+ (on ? " луч ВКЛ" : " луч выкл")
					+ " (" + src + ")"
					+ " vol=" + vol.ToString("F2")
					+ " яркость=" + wantIn.ToString("F3") + "/" + wantOut.ToString("F3")
					+ " " + DescribeBeamRuntime(entry, camPos));
			}
			}
		}

	// Принудительно протолкнуть поля в материал: у созданного кодом
	// компонента трекинг изменений выключен, иначе материал навсегда
	// остаётся на значениях момента создания.
	private static MethodInfo beamUpdateMethod;

	private static void PushBeamUpdate(Component beam)
	{
		if (beamUpdateMethod == null)
		{
			try
			{
				beamUpdateMethod = vlbType.GetMethod("UpdateAfterManualPropertyChange",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			catch (Exception)
			{
			}
			if (beamUpdateMethod == null)
			{
				return;
			}
		}
		try
		{
			beamUpdateMethod.Invoke(beam, null);
		}
		catch (Exception)
		{
		}
	}

	// Рантайм-состояние луча для диагностики: есть ли геометрия, включён
	// ли, дистанция до камеры.
	private string DescribeBeamRuntime(BeamEntry entry, Vector3 camPos)
	{
		string geom = "?";
		string active = "?";
		string mesh = "?";
		try
		{
			PropertyInfo hasGeometry = vlbType.GetProperty("hasGeometry",
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (hasGeometry != null)
			{
				object value = hasGeometry.GetValue(entry.beam, null);
				geom = (value is bool && (bool)value) ? "геом=есть" : "геом=НЕТ";
			}
		}
		catch (Exception)
		{
		}
		// Сам меш конуса: null/число вершин. Пустой меш при живой
		// геометрии = конус не построился (не тот тип меша и т.п.).
		try
		{
			FieldInfo geomField = vlbType.GetField("m_BeamGeom",
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			object beamGeom = geomField != null ? geomField.GetValue(entry.beam) : null;
			if (beamGeom == null)
			{
				mesh = "меш-объект=null";
			}
			else
			{
				Type geomType = beamGeom.GetType();
				MemberInfo meshMember = null;
				PropertyInfo coneProp = geomType.GetProperty("coneMesh",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (coneProp != null)
				{
					meshMember = coneProp;
				}
				else
				{
					meshMember = geomType.GetField("coneMesh",
						BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				}
				object meshObj = null;
				if (meshMember is PropertyInfo)
				{
					meshObj = ((PropertyInfo)meshMember).GetValue(beamGeom, null);
				}
				else if (meshMember is FieldInfo)
				{
					meshObj = ((FieldInfo)meshMember).GetValue(beamGeom);
				}
				Mesh coneMesh = meshObj as Mesh;
				mesh = coneMesh == null ? "меш=null" : "меш=" + coneMesh.vertexCount + " вершин";
			}
		}
		catch (Exception)
		{
			mesh = "меш=?";
		}
		try
		{
			MonoBehaviour mono = entry.beam as MonoBehaviour;
			if (mono != null)
			{
				active = "comp=" + (mono.enabled ? "вкл" : "выкл")
					+ " go=" + (mono.gameObject.activeInHierarchy ? "активен" : "НЕАКТИВЕН");
			}
		}
		catch (Exception)
		{
		}
		float dist = -1f;
		try
		{
			dist = Vector3.Distance(entry.beamGo.transform.position, camPos);
		}
		catch (Exception)
		{
		}
		return "рантайм: " + geom + " " + active + " " + mesh + " дист=" + (dist < 0f ? "?" : dist.ToString("F0") + "м");
	}

	// Дерево рендера луча: ребёнок Beam Geometry, его MeshRenderer
	// (вкл? материал? шейдер? границы?). Сравнение нашего дерева с
	// эталонным покажет, чем рендер отличается.
	private void DumpBeamTree(string who, GameObject beamGo)
	{
		if (beamGo == null)
		{
			TE3Log.Write("СВЕТ", "ДЕРЕВО " + who + ": объекта нет");
			return;
		}
		TE3Log.Write("СВЕТ", "ДЕРЕВО " + who + ": activeSelf=" + beamGo.activeSelf
			+ " activeInHierarchy=" + beamGo.activeInHierarchy
			+ " layer=" + beamGo.layer + " детей=" + beamGo.transform.childCount
			+ " поз=" + Vec(beamGo.transform.position));
		for (int i = 0; i < beamGo.transform.childCount; i++)
		{
			Transform child = beamGo.transform.GetChild(i);
			if (child == null)
			{
				continue;
			}
			string line = "ДЕРЕВО " + who + " ребёнок[" + i + "] " + child.name
				+ " active=" + child.gameObject.activeSelf
				+ " масштаб=" + Vec(child.localScale);
			MeshRenderer renderer = child.GetComponent<MeshRenderer>();
			if (renderer == null)
			{
				line += " БЕЗ MeshRenderer";
			}
			else
			{
				Material material = null;
				string shaderName = "?";
				try
				{
					material = renderer.sharedMaterial;
					if (material != null && material.shader != null)
					{
						shaderName = material.shader.name;
					}
				}
				catch (Exception)
				{
				}
				Bounds bounds = new Bounds();
				try
				{
					bounds = renderer.bounds;
				}
				catch (Exception)
				{
				}
				line += " renderer=" + (renderer.enabled ? "вкл" : "ВЫКЛ")
					+ " материал=" + (material != null ? "есть" : "НЕТ")
					+ " шейдер=" + shaderName
					+ " границы=" + Vec(bounds.center) + " р=" + Vec(bounds.size);
			}
			TE3Log.Write("СВЕТ", line);
		}
	}

	// Чужие статические лучи (прокси из префаба без контроллера светили
	// бы всегда): ищем по ВСЕМУ вагону, а не только на спотах, гасим все,
	// что не наше. Наши живут на объектах TE3Beam_*, остальные — чужие.
	// Путь объекта пишем в лог — видно, что удалять в Unity-проекте.
	private readonly HashSet<Component> ownBeams = new HashSet<Component>();
	private float straySweepTimer;

	private void SweepStrayBeams()
	{
		if (!ResolveVlbType() || car == null)
		{
			return;
		}
		Component[] all = null;
		try
		{
			all = car.GetComponentsInChildren(vlbType, true);
		}
		catch (Exception)
		{
			return;
		}
		if (all == null)
		{
			return;
		}
		for (int i = 0; i < all.Length; i++)
		{
			Component beam = all[i];
			if (beam == null || ownBeams.Contains(beam))
			{
				continue;
			}
			string path = BeamPath(beam.gameObject);
			// Не гасим, а УДАЛЯЕМ: выключенный компонент fade-корутина
			// всё равно включает обратно (см. тик), удаление — навсегда.
			try
			{
				UnityEngine.Object.Destroy(beam.gameObject);
			}
			catch (Exception)
			{
			}
			TE3Log.Write("СВЕТ", "чужой статический луч удалён: " + path);
		}
	}

	private static string BeamPath(GameObject go)
	{
		if (go == null)
		{
			return "?";
		}
		string path = go.name;
		Transform parent = go.transform.parent;
		int depth = 0;
		while (parent != null && depth < 6)
		{
			path = parent.name + "/" + path;
			parent = parent.parent;
			depth++;
		}
		return path;
	}

	private static Type FindTypeAcrossAssemblies(string fullName)
	{
		try
		{
			Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
			for (int i = 0; i < assemblies.Length; i++)
			{
				Type found = null;
				try
				{
					found = assemblies[i].GetType(fullName, false);
				}
				catch (Exception)
				{
				}
				if (found != null)
				{
					return found;
				}
			}
		}
		catch (Exception)
		{
		}
		return null;
	}

	private static float GetVolumetricness(Vector3 pos)
	{
		if (!weatherResolved || (weatherInstance == null && Time.time >= weatherNextRetry))
		{
			weatherResolved = true;
			weatherNextRetry = Time.time + 30f;
			try
			{
				// Драйвер живёт в отдельной DV.WeatherSystem.dll: ищем тип
				// по всем загруженным сборкам, а не в Assembly-CSharp.
				weatherType = FindTypeAcrossAssemblies("DV.WeatherSystem.WeatherDriver");
				if (weatherType != null)
				{
					// Инстанс — через синглтон SingletonBehaviour<T>.Instance,
					// запасной путь — поиск по сцене.
					try
					{
						Type singletonBase = weatherType.BaseType;
						if (singletonBase != null)
						{
							PropertyInfo instanceProp = singletonBase.GetProperty("Instance",
								BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
							if (instanceProp != null)
							{
								weatherInstance = instanceProp.GetValue(null, null)
									as UnityEngine.Object;
							}
						}
					}
					catch (Exception)
					{
					}
					if (weatherInstance == null)
					{
						weatherInstance = UnityEngine.Object.FindObjectOfType(weatherType);
					}
				if (weatherInstance != null)
				{
					// Час суток берём через Te3WeatherTime.TryHours — здесь
					// остаётся только плотность тумана для яркости лучей.
					volumetricnessMethod = weatherType.GetMethod("GetVolumetricness",
						BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (volumetricnessMethod != null && !weatherFallbackLogged)
					{
						weatherFallbackLogged = true;
						TE3Log.Write("СВЕТ", "драйвер погоды найден — яркость за погодой");
					}
				}
				}
			}
			catch (Exception)
			{
			}
		}
			if (weatherInstance != null && volumetricnessMethod != null)
			{
				try
				{
					object result = volumetricnessMethod.Invoke(weatherInstance, new object[] { pos });
					if (result is float)
					{
						return Mathf.Clamp01((float)result);
					}
				}
				catch (Exception)
				{
				}
			}
			if (!weatherFallbackLogged)
			{
				weatherFallbackLogged = true;
				TE3Log.Write("СВЕТ", "драйвер погоды не найден — лучи на полной яркости");
			}
			return 1f;
		}

		// Час суток 0..24 у драйвера погоды (для ночного порога).
	// Ночь: от NightStartHour до NightEndHour через полночь.
	private static float weatherStatusTimer;

	private static bool IsNight()
	{
		// Час читаем общим резолвом (Te3WeatherTime): он же кормит часы на
		// щитке, и второй экземпляр рефлекса в этом файле — это ровно то
		// дублирование, от которого предостерегает комментарий SimPortReader.
		float hour;
		if (!Te3WeatherTime.TryHours(out hour))
		{
			return false;
		}
		return hour >= NightStartHour || hour <= NightEndHour;
	}

	private static bool ResolveVlbType()
		{
			if (!vlbResolved)
			{
				vlbResolved = true;
				try
				{
					vlbType = Type.GetType("VLB.VolumetricLightBeam, Assembly-CSharp");
				}
				catch (Exception)
				{
				}
				if (vlbType == null)
				{
					TE3Log.Write("СВЕТ", "ОШИБКА: класс VLB.VolumetricLightBeam не найден — лучей не будет");
					Main.BootLog("СВЕТ ОШИБКА: класс VLB.VolumetricLightBeam не найден");
				}
			}
			return vlbType != null;
		}

		private static void SetField(Component target, string name, object value)
		{
			FieldInfo field = vlbType.GetField(name,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (field == null)
			{
				TE3Log.Write("СВЕТ", "ОШИБКА: поля " + name + " нет в игровом VLB");
				return;
			}
			field.SetValue(target, value);
		}

		private static void SetEnumField(Component target, string fieldName, string valueName)
	{
		try
		{
			FieldInfo field = vlbType.GetField(fieldName,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (field == null)
			{
				TE3Log.Write("СВЕТ", "ОШИБКА: поля " + fieldName + " нет в игровом VLB");
				return;
			}
			object value = Enum.Parse(field.FieldType, valueName, true);
			field.SetValue(target, value);
		}
		catch (Exception ex)
		{
			TE3Log.Write("СВЕТ", "ОШИБКА: enum " + fieldName + "=" + valueName + ": " + ex.Message);
		}
	}

	private static float GetField(Component target, string name, float fallback)
		{
			FieldInfo field = vlbType.GetField(name,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (field == null)
			{
				return fallback;
			}
			try
			{
				object value = field.GetValue(target);
				if (value is float)
				{
					return (float)value;
				}
			}
			catch (Exception)
			{
			}
			return fallback;
		}
	}
}
