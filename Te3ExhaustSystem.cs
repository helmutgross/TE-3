using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.XR;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace TE3Logic
{
	// Хост выхлопа ТЭ-3: свой ParticleSystem поверх штатного ExhaustEngineSmoke
	// (оригинал гасим, его текстуры/материал забираем), шиммер — шейдером
	// HeatShimmer из TurboTurbo (файл turboturbo_assets рядом с модом, запасной
	// путь — папка самого TurboTurbo). Хост TurboTurbo на своей секции глушим,
	// чтобы не было двойного дыма.
	//
	// Принцип и калибровка — как у М62 один в один, отличия только входные:
	// 16 позиций контроллера (у М62 15) и мощность секции 1472 кВт (2Д100).
	// Улучшения из TurboTurbo, которых в М62 не было:
	//   шиммер: freq 6, animSpeed 0,5/2, rate 5/10, lifetime 1,5,
	//     размер по гладкой кривой 0,8→4,8, плавучесть скоростью 0,65
	//     вместо гравитации, пол силы 0,1, очередь 2990 (марево ПОД дымом);
	//   эмиссия со сдвигом назад на vel*dt (не комкуется у среза трубы);
	//   гладкая кривая роста BakeSizeCurve вместо двухточечной Linear.
	public class Te3ExhaustSystem : MonoBehaviour
	{
		private const string ExhaustPmName = "ExhaustEngineSmoke";

		private static bool IsSmokeLikeName(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return false;
			}
			string n = name.ToLowerInvariant();
			return n.IndexOf("exhaust", StringComparison.Ordinal) >= 0
				|| n.IndexOf("smoke", StringComparison.Ordinal) >= 0
				|| n.IndexOf("fume", StringComparison.Ordinal) >= 0
				|| n.IndexOf("diesel", StringComparison.Ordinal) >= 0
				|| n.IndexOf("dizel", StringComparison.Ordinal) >= 0
				|| n.IndexOf("chimney", StringComparison.Ordinal) >= 0
				|| n.IndexOf("trub", StringComparison.Ordinal) >= 0;
		}

		private static float ExhT01(float t)
		{
			return Mathf.Clamp01((t - 0.01f) / 0.29f);
		}

		private static float ExhMap(float t, float min, float max)
		{
			return Mathf.Lerp(min, max, ExhT01(t));
		}

		private const string TurboTurboAssemblyName = "TurboTurbo";
		private const string TurboHostTypeName = "TurboTurbo.Runtime.EngineSimulationHost";

		private static readonly int PropIdStrength = Shader.PropertyToID("_Strength");
		private static readonly int PropIdEffectRadius = Shader.PropertyToID("_EffectRadius");
		private static readonly int PropIdAnimTime = Shader.PropertyToID("_AnimTime");
		private static readonly int PropIdFreq = Shader.PropertyToID("_Freq");

		// Полный smoke-пайплайн TurboTurbo: кастомный шейдер + атлас.
		// Атлас — ванильный Cloud01_8x8 (всегда в игре, ищем в рантайме),
		// шейдер — из turboturbo_assets рядом с модом. Плотность кодируется
		// в альфу частицы (sqrt(mass/rate/scale)), шейдер её читает:
		// освещение, тени, дистанционные затухания, софт-партиклс.
		private const string SmokeAtlasName = "Cloud01_8x8";

		private static readonly int PropIdSaturation = Shader.PropertyToID("_Saturation");
		private static readonly int PropIdMaxShadowFloor = Shader.PropertyToID("_MaxShadowFloor");
		private static readonly int PropIdMinFadeDist = Shader.PropertyToID("_MinFadeDist");
		private static readonly int PropIdMaxFadeDist = Shader.PropertyToID("_MaxFadeDist");
		private static readonly int PropIdDensityScale = Shader.PropertyToID("_DensityScale");
		private static readonly int PropIdDensityFalloff = Shader.PropertyToID("_DensityFalloff");
		private static readonly int PropIdSoftParticlesFade = Shader.PropertyToID("_SoftParticlesFade");
		private static readonly int PropIdFadeInSeconds = Shader.PropertyToID("_FadeInSeconds");

		private static Texture2D cachedSmokeAtlas;
		private static Shader cachedSmokeShader;
		private static bool smokeAssetsSearched;

		private static Shader cachedShimmerShader;
		private static Shader cachedVrShimmerShader;
		private static bool shimmerSearchDone;
		private static bool shimmerBundleLogged;
		private static Transform cachedOriginShift;
		private static bool originShiftResolved;

		// Дизель секции: номинальная мощность 2Д100, кВт. Нагрузка для
		// модели дыма — доля от неё.
		private const float RatedPowerW = 1472f * 1000f;
		// Позиций контроллера КВ: 0 + 16 (у М62 было 15).
		private const int NotchCount = 16;

		private TE3_395_Behavior behavior;
		private TrainCar trainCar;

		// Стек выхлопа: свой дым + своё марево на каждую трубу секции.
		// Раньше брался только первый найденный ExhaustEngineSmoke, и у
		// двухтрубной секции дымила одна труба.
		// Последние записанные значения параметров частиц (для
		// записи только при изменении).
		private sealed class ExhaustDynamic
		{
			public float gravity;
			public float sx;
			public float sy;
			public float sz;
		}

		private sealed class ExhaustStack
		{
			public ParticleSystem smoke;
			public Transform mouth;
			public ParticleSystem shimmer;
			public bool custom;
			public ExhaustDynamic dynamic;
		}

		private readonly List<ExhaustStack> stacks = new List<ExhaustStack>();
		private Transform simSpace;

		private readonly Te3ExhaustSmokeModel model = new Te3ExhaustSmokeModel();
		private float emitAccumulator;
		private int nextSmokeStack;
		private float boost;
		private float kickPulse;
		private int prevNotch = -1;
		private float autoHeavy;
		private float heavySmoothed;

		private Material shimmerMat;
		private Shader shimmerShader;
		private float shimmerAccumulator;
		private int nextShimmerStack;
		private float animTime;
		private bool shimmerOk;
		private bool shimmerEmitOk;
		private bool pStrength;
		private bool pRadius;
		private bool pAnimTime;
		private bool pFreq;

		private GameObject originalSmokeGo;
		private ParticleSystemRenderer originalSmokeRenderer;
		// Кэш Rigidbody: раньше GetComponent звался дважды в кадре.
		private Rigidbody cachedRb;
		private bool bound;

		// True — едем полным пайплайном TT (шейдер+атлас). False — шейдер
		// или атлас не нашлись: дым идёт старым путём (ванильный материал,
		// альфа из модели напрямую), шиммер при этом всё равно свой.
		private bool customSmoke;
		private Material smokeMat;
		private float densityScale = 1f;

		private bool turboChecked;
		private bool turboPresent;
		private bool turboSuppressed;
		private float turboRetryTime;
		private float assetsRetryTime;

		private FastPort engineOnPort;
		private FastPort rpmNormPort;
		private FastPort throttlePort;

		public static void Attach(TrainCar target)
		{
			if (target == null || target.GetComponent<Te3ExhaustSystem>() != null)
			{
				return;
			}
			target.gameObject.AddComponent<Te3ExhaustSystem>();
		}

		private void Start()
		{
			StartCoroutine(BindRoutine());
		}

		private void OnDestroy()
		{
			for (int i = 0; i < stacks.Count; i++)
			{
				ExhaustStack st = stacks[i];
				if (st == null)
				{
					continue;
				}
				// Если материал дыма присвоен только нашему
				// рендереру — он наш, уничтожаем. Иначе Unity
				// оставит его в памяти до Resources.UnloadUnusedAssets.
				if (st.smoke != null)
				{
					ParticleSystemRenderer r = st.smoke.GetComponent<ParticleSystemRenderer>();
					if (r != null && r.material != null)
					{
						Object.Destroy(r.material);
					}
					Object.Destroy(st.smoke.gameObject);
				}
				if (st.shimmer != null)
				{
					ParticleSystemRenderer r = st.shimmer.GetComponent<ParticleSystemRenderer>();
					if (r != null && r.material != null && r.material != shimmerMat)
					{
						Object.Destroy(r.material);
					}
					Object.Destroy(st.shimmer.gameObject);
				}
			}
			if (smokeMat != null)
			{
				Object.Destroy(smokeMat);
				smokeMat = null;
			}
			if (shimmerMat != null)
			{
				Object.Destroy(shimmerMat);
				shimmerMat = null;
			}
			// Ванильный дым был погашен навсегда — возвращаем,
			// иначе вагон останется без выхлопа.
			if (originalSmokeGo != null)
			{
				try
				{
					originalSmokeGo.SetActive(true);
				}
				catch (Exception)
				{
				}
			}
		}

		private IEnumerator BindRoutine()
		{
			int tries = 0;
			while (tries < 30)
			{
				tries++;
				if (behavior == null)
				{
					behavior = GetComponent<TE3_395_Behavior>();
				}
				if (trainCar == null)
				{
					trainCar = GetComponent<TrainCar>();
				}
				if (behavior != null && trainCar != null)
				{
					break;
				}
				yield return new WaitForSeconds(0.25f);
			}
			if (behavior == null || trainCar == null)
			{
				TE3Log.Write("ДЫМ", "нет TE3_395_Behavior/TrainCar — выключен");
				yield break;
			}
			SimPortReader.TryGet(trainCar, "de.ENGINE_ON", out engineOnPort);
			SimPortReader.TryGet(trainCar, "de.RPM_NORMALIZED", out rpmNormPort);
			SimPortReader.TryGet(trainCar, "throttle.EXT_IN", out throttlePort);
			yield return BindSmokeRoutine();
			FindShimmer();
			bound = true;
		}

		private IEnumerator BindSmokeRoutine()
		{
			int tries = 0;
			while (tries < 60)
			{
				tries++;
				List<ParticleSystem> found = FindExhaustParticleSystems();
				if (found.Count > 0)
				{
					for (int i = 0; i < found.Count; i++)
					{
						ParticleSystem ps = found[i];
						GameObject go = ps != null ? ps.gameObject : null;
						int psOnSameGo = go != null ? go.GetComponents<ParticleSystem>().Length : -1;
						Vector3 wpos = ps != null ? ps.transform.position : Vector3.zero;
						TE3Log.Write("ДЫМ", "найден [" + i + "] go=" + (go != null ? go.name : "null")
							+ " id=" + (ps != null ? ps.GetInstanceID().ToString() : "?")
							+ " PSнаГО=" + psOnSameGo
							+ " поз=" + wpos.ToString("F2"));
						DoBindSmoke(found[i]);
					}
					TE3Log.Write("ДЫМ", "труб со своим дымом: " + stacks.Count);
					yield break;
				}
				yield return new WaitForSeconds(0.25f);
			}
			// 15 секунд поиска и ничего: префаб другой. Раньше
			// было молчание: bound=true при пустых stacks — дыма
			// нет, и никто не поймёт почему (диагностика только по
			// отсутствию строк [ДЫМ]).
			TE3Log.Write("ДЫМ", "выхлопная частица не найдена за 15 с: дым мода не работает, префаб=" + (trainCar != null ? trainCar.name : "?"));
		}

		// Все выхлопные системы секции: точное имя плюс дубли Unity.
		// В префабе близнецы 2Д100 лежат как "ExhaustEngineSmoke" +
		// "ExhaustEngineSmoke (1)", а в рантайме Unity дописывает "(Clone)":
		// "ExhaustEngineSmoke(Clone)" и "ExhaustEngineSmoke (1)(Clone)".
		// Поэтому сравниваем по ПРЕФИКСУ: точное равенство в рантайме
		// не срабатывает никогда, и раньше бралась только одна труба.
		private List<ParticleSystem> FindExhaustParticleSystems()
		{
			List<ParticleSystem> all = new List<ParticleSystem>();
			GetComponentsInChildren<ParticleSystem>(true, all);
			List<ParticleSystem> exact = new List<ParticleSystem>();
			ParticleSystem best = null;
			for (int i = 0; i < all.Count; i++)
			{
				ParticleSystem ps = all[i];
				if (ps == null)
				{
					continue;
				}
				string psName = ps.gameObject.name;
				if (psName.StartsWith(ExhaustPmName, StringComparison.Ordinal))
				{
					exact.Add(ps);
					continue;
				}
				if (best == null && IsSmokeLikeName(psName))
				{
					best = ps;
				}
			}
			if (exact.Count > 0)
			{
				return exact;
			}
			List<ParticleSystem> single = new List<ParticleSystem>();
			if (best != null)
			{
				single.Add(best);
			}
			return single;
		}

		private void DoBindSmoke(ParticleSystem originalPs)
		{
			originalSmokeGo = originalPs.gameObject;
			originalSmokeRenderer = originalPs.GetComponent<ParticleSystemRenderer>();

			simSpace = ResolveOriginShiftSpace();

			GameObject own = new GameObject("TE3ExhaustSmoke");
			own.transform.SetParent(transform, true);
			own.transform.position = originalPs.transform.position;
			own.transform.rotation = originalPs.transform.rotation;
			ParticleSystem ownPs = own.AddComponent<ParticleSystem>();

			FindSmokeAssets();
			ConfigureSmokePm(ownPs, originalPs);
			originalSmokeGo.SetActive(false);

			ownPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
			ownPs.Play();
			ExhaustStack stack = new ExhaustStack();
			stack.smoke = ownPs;
			stack.mouth = own.transform;
			stack.custom = customSmoke;
			stacks.Add(stack);
			TE3Log.Write("ДЫМ", "свой дым привязан к " + originalPs.gameObject.name
				+ " пайплайн=" + (customSmoke ? "TurboTurbo (шейдер+атлас)" : "простой (ванильный материал)"));
		}

		// Атлас — ванильный, шейдер — из бандла. Успех запоминаем, а
		// неудачу — НЕТ: если бандл не открылся (ранний спавн, перезаход
		// в сейв без перезапуска — статика уже защёлкнута, а ассет бандла
		// выгружен), повторяем поиск позже, а не сидим весь заезд на
		// запасном пути. Проверка `== null` ловит и уничтоженные ассеты.
		private static bool smokeFailureLogged;

		private static bool IsVrActive => XRSettings.enabled && XRSettings.isDeviceActive;

		private void FindSmokeAssets()
		{
			// TurboTurbo/Smoke samples camera depth without stereo UVs.
			// Use the original exhaust material for the same particles in VR.
			if (IsVrActive)
			{
				customSmoke = false;
				return;
			}
			if (!smokeAssetsSearched || cachedSmokeShader == null || cachedSmokeAtlas == null)
			{
				smokeAssetsSearched = true;
				try
				{
					// Быстрый путь: Resources.Load по имени — порядок быстроты
					// выше, чем FindObjectsOfTypeAll (которое сканирует ВСЕ
					// текстуры в памяти, их может быть тысячи на замудленном
					// модельно наборе).
					cachedSmokeAtlas = Resources.Load<Texture2D>(SmokeAtlasName);
					if (cachedSmokeAtlas == null)
					{
						// Фолбэк: полное сканирование, если быстрый путь не сработал.
						Texture2D[] all = Resources.FindObjectsOfTypeAll<Texture2D>();
						for (int i = 0; i < all.Length; i++)
						{
							if (all[i] != null && all[i].name == SmokeAtlasName)
							{
								cachedSmokeAtlas = all[i];
								break;
							}
						}
					}
				}
				catch (Exception)
				{
				}
				cachedSmokeShader = LoadShaderFromBundle(SmokeShaderName);
				if (cachedSmokeAtlas != null && cachedSmokeShader != null)
				{
					smokeFailureLogged = false;
					TE3Log.Write("ДЫМ", "smoke-ассеты: атлас=есть шейдер=есть");
				}
				else if (!smokeFailureLogged)
				{
					smokeFailureLogged = true;
					TE3Log.Write("ДЫМ", "smoke-ассеты: атлас=" + (cachedSmokeAtlas != null ? "есть" : "НЕТ")
						+ " шейдер=" + (cachedSmokeShader != null ? "есть" : "НЕТ") + " — повторю позже");
				}
			}
			customSmoke = cachedSmokeAtlas != null && cachedSmokeShader != null;
			if (customSmoke)
			{
				// Масштаб плотности: пиковая масса модели к пиковому рейту.
				densityScale = Mathf.Max(0.0001f,
					model.MaxParticulateMass / Mathf.Max(1f, 75f));
			}
		}

		// Бандл открываем из БАЙТ (LoadFromMemory), хэндл не кэшируем.
		// LoadFromFile держал файл замапленным: любое повторное открытие
		// того же файла в том же процессе (перезаход в сейв без выхода,
		// горячая перезагрузка сборки) молча возвращало null — и дым
		// падал на запасной путь, а шиммер гас. Байты читаем, файл сразу
		// отпускаем, бандл выгружаем после извлечения шейдера: каждая
		// попытка независима, шейдеры при Unload(false) живут дальше.
		private static AssetBundle OpenShimmerBundleOnce(string bundleFile)
		{
			string path = null;
			if (Main.mod != null)
			{
				path = Path.Combine(Main.mod.Path, bundleFile);
			}
			if (string.IsNullOrEmpty(path) || !File.Exists(path))
			{
				if (!smokeFailureLogged)
				{
					smokeFailureLogged = true;
					TE3Log.Write("ДЫМ", "бандл: нет файла (Main.mod="
						+ (Main.mod != null ? "есть" : "null") + " путь=" + (path ?? "null") + ")");
				}
				return null;
			}
			try
			{
				byte[] bytes = File.ReadAllBytes(path);
				AssetBundle bundle = AssetBundle.LoadFromMemory(bytes);
				if (bundle == null && !smokeFailureLogged)
				{
					smokeFailureLogged = true;
					TE3Log.Write("ДЫМ", "бандл: LoadFromMemory вернул null, байт=" + bytes.Length);
				}
				return bundle;
			}
			catch (Exception ex)
			{
				if (!smokeFailureLogged)
				{
					smokeFailureLogged = true;
					TE3Log.Write("ДЫМ", "бандл: ошибка чтения: " + ex.GetType().Name);
				}
				return null;
			}
		}

		private static Shader LoadShaderFromBundle(string wantedFileLower, string bundleFile = ShimmerBundleFileName)
		{
			AssetBundle bundle = OpenShimmerBundleOnce(bundleFile);
			if (bundle == null)
			{
				return null;
			}
			Shader found = null;
			try
			{
				string[] names = bundle.GetAllAssetNames();
				if (bundleFile == ShimmerBundleFileName && !shimmerBundleLogged)
				{
					shimmerBundleLogged = true;
					TE3Log.Write("ДЫМ", "бандл " + ShimmerBundleFileName + ": ассетов=" + names.Length
						+ " [" + string.Join(", ", names) + "]");
				}
				for (int i = 0; i < names.Length; i++)
				{
					string shortName = names[i];
					int slash = shortName.LastIndexOf('/');
					if (slash >= 0)
					{
						shortName = shortName.Substring(slash + 1);
					}
					if (string.Equals(shortName, wantedFileLower, StringComparison.OrdinalIgnoreCase))
					{
						found = bundle.LoadAsset<Shader>(names[i]);
						if (found != null)
						{
							break;
						}
					}
				}
			}
			catch (Exception ex)
			{
				if (!smokeFailureLogged)
				{
					smokeFailureLogged = true;
					TE3Log.Write("ДЫМ", "бандл: ошибка чтения: " + ex.GetType().Name);
				}
			}
			try
			{
				bundle.Unload(false);
			}
			catch (Exception)
			{
			}
			return found;
		}

		private void ConfigureSmokePm(ParticleSystem ownPs, ParticleSystem originalPs)
		{
			ParticleSystem smokePs = ownPs;
			ParticleSystem.MainModule main = smokePs.main;
			main.maxParticles = 1200;
			main.gravityModifier = 0f;
			if (simSpace != null)
			{
				main.simulationSpace = ParticleSystemSimulationSpace.Custom;
				main.customSimulationSpace = simSpace;
			}
			else
			{
				// Смещение мира не найдено: ToSim/ToSimDir дают
				// ЛОКАЛЬНЫЕ координаты — значит пространство
				// симуляции должно быть Local, а не World: иначе
				// дым рождается у начала координат мира.
				main.simulationSpace = ParticleSystemSimulationSpace.Local;
				main.customSimulationSpace = null;
			}
			ParticleSystem.SizeOverLifetimeModule sol = smokePs.sizeOverLifetime;
			sol.enabled = true;
			sol.size = new ParticleSystem.MinMaxCurve(1f, BakeSizeCurve(0.39f, 6f, 0.65f));
			ParticleSystem.LimitVelocityOverLifetimeModule lv = smokePs.limitVelocityOverLifetime;
			lv.enabled = true;
			lv.space = ParticleSystemSimulationSpace.Local;
			lv.limit = 1000f;
			lv.dampen = 0f;
			lv.drag = 0.6f;
			lv.multiplyDragByParticleSize = false;
			lv.multiplyDragByParticleVelocity = true;
			ParticleSystem.NoiseModule noise = smokePs.noise;
			noise.enabled = true;
			noise.quality = ParticleSystemNoiseQuality.High;
			noise.frequency = 0.5f;
			noise.strength = 1.25f;
			noise.damping = true;
			noise.separateAxes = true;
			noise.scrollSpeed = 0f;
			noise.remapEnabled = false;
			ParticleSystem.VelocityOverLifetimeModule vv = smokePs.velocityOverLifetime;
			vv.enabled = true;
			vv.space = ParticleSystemSimulationSpace.Local;
			vv.x = 0f;
			vv.y = 0.1f;
			vv.z = 0f;
			ParticleSystem.EmissionModule emission = smokePs.emission;
			emission.enabled = false;
			ParticleSystemRenderer ownRenderer = smokePs.GetComponent<ParticleSystemRenderer>();
			if (customSmoke)
			{
				// Полный пайплайн: атлас 8x8, вершинные потоки под шейдер,
				// вертикальные билборды (столб марева ровно стоит).
				ParticleSystem.TextureSheetAnimationModule sheet = smokePs.textureSheetAnimation;
				sheet.enabled = true;
				sheet.numTilesX = 8;
				sheet.numTilesY = 8;
				sheet.mode = ParticleSystemAnimationMode.Grid;
				sheet.cycleCount = 1;
				sheet.frameOverTime = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0f, 1f, 1f));
				sheet.startFrame = new ParticleSystem.MinMaxCurve(0f, 1f);
				ownRenderer.sortMode = (ParticleSystemSortMode)3;
				ownRenderer.SetActiveVertexStreams(new List<ParticleSystemVertexStream>
				{
					(ParticleSystemVertexStream)0,
					(ParticleSystemVertexStream)3,
					(ParticleSystemVertexStream)4,
					(ParticleSystemVertexStream)12,
					(ParticleSystemVertexStream)21,
					(ParticleSystemVertexStream)22
				});
				smokeMat = new Material(cachedSmokeShader)
				{
					name = "TE3ExhaustSmokeMat"
				};
				smokeMat.mainTexture = cachedSmokeAtlas;
				SetSmokeFloat(PropIdSaturation, 0.35f);
				SetSmokeFloat(PropIdMaxShadowFloor, 0.65f);
				SetSmokeFloat(PropIdMinFadeDist, 1.5f);
				SetSmokeFloat(PropIdMaxFadeDist, 2.5f);
				SetSmokeFloat(PropIdDensityScale, densityScale);
				SetSmokeFloat(PropIdDensityFalloff, 1.8f);
				SetSmokeFloat(PropIdSoftParticlesFade, 0.15f);
				SetSmokeFloat(PropIdFadeInSeconds, 0.07f);
				ownRenderer.material = smokeMat;
			}
			else
			{
				// Запасной путь: текстуры и материал ванильного выхлопа.
				// originalPs может быть null при позднем переводе уже
				// привязанного стека на полный пайплайн — тогда ветка
				// всё равно не исполняется (customSmoke уже true).
				if (originalPs != null)
				{
					ParticleSystem.TextureSheetAnimationModule tsam = originalPs.textureSheetAnimation;
					if (tsam.enabled)
					{
						ParticleSystem.TextureSheetAnimationModule dst = smokePs.textureSheetAnimation;
						dst.enabled = true;
						dst.numTilesX = tsam.numTilesX;
						dst.numTilesY = tsam.numTilesY;
						dst.mode = tsam.mode;
						dst.cycleCount = tsam.cycleCount;
						dst.frameOverTime = tsam.frameOverTime;
						dst.startFrame = tsam.startFrame;
					}
				}
				Gradient gradient = new Gradient();
				gradient.SetKeys(new GradientColorKey[]
				{
					new GradientColorKey(Color.white, 0f),
					new GradientColorKey(Color.white, 1f)
				}, new GradientAlphaKey[]
				{
					new GradientAlphaKey(0f, 0f),
					new GradientAlphaKey(1f, 0.025f),
					new GradientAlphaKey(1f, 0.4f),
					new GradientAlphaKey(0f, 1f)
				});
				ParticleSystem.ColorOverLifetimeModule col = smokePs.colorOverLifetime;
				col.enabled = true;
				col.color = new ParticleSystem.MinMaxGradient(gradient);
				if (originalPs != null && originalSmokeRenderer != null)
				{
					if (originalSmokeRenderer.sharedMaterial != null)
					{
						ownRenderer.material = new Material(originalSmokeRenderer.sharedMaterial)
						{
							name = "TE3ExhaustSmokeMat"
						};
					}
					ownRenderer.renderMode = originalSmokeRenderer.renderMode;
					if (originalSmokeRenderer.renderMode == ParticleSystemRenderMode.Mesh)
					{
						ownRenderer.mesh = originalSmokeRenderer.mesh;
					}
					ownRenderer.sortMode = originalSmokeRenderer.sortMode;
				}
			}
		}

		private void SetSmokeFloat(int propId, float value)
		{
			if (smokeMat != null && smokeMat.HasProperty(propId))
			{
				smokeMat.SetFloat(propId, value);
			}
		}

		// Плотность в альфу (TurboTurbo): шейдер читает её как массу столба.
		private Color EncodeDensityColor(Color modelColor, float emissionRate)
		{
			float encoded = emissionRate > 0f
				? Mathf.Clamp01(model.ParticulateMass / emissionRate / densityScale) : 0f;
			return new Color(modelColor.r, modelColor.g, modelColor.b, Mathf.Pow(encoded, 0.5f));
		}

		// Гладкая кривая роста частицы (TurboTurbo), вместо двухточечной
		// Linear: 17 ключей со сглаженными касательными.
		private static AnimationCurve BakeSizeCurve(float startSize, float endSize, float exponent)
		{
			float ratio = Mathf.Max(0.01f, endSize / Mathf.Max(0.01f, startSize));
			exponent = Mathf.Clamp(exponent, 0.05f, 4f);
			float[] t = new float[17];
			float[] v = new float[17];
			for (int i = 0; i <= 16; i++)
			{
				t[i] = (float)i / 16f;
				v[i] = Mathf.LerpUnclamped(1f, ratio, Mathf.Pow(t[i], exponent));
			}
			Keyframe[] keys = new Keyframe[17];
			for (int j = 0; j <= 16; j++)
			{
				int prev = Mathf.Max(0, j - 1);
				int next = Mathf.Min(16, j + 1);
				float slope = (v[next] - v[prev]) / (t[next] - t[prev]);
				keys[j] = new Keyframe(t[j], v[j], slope, slope);
			}
			return new AnimationCurve(keys);
		}

		private const string ShimmerBundleFileName = "turboturbo_assets";
		private const string ShimmerShaderName = "heatshimmer.shader";
		private const string VrShimmerBundleFileName = "te3_heatshimmer_vr";
		private const string VrShimmerShaderName = "heatshimmervr.shader";
		private const string SmokeShaderName = "smokeshader.shader";

		private static bool shimmerFailureLogged;
		private static bool vrShimmerFailureLogged;
		private static bool vrShimmerLogged;

		private void FindShimmer()
		{
			if (IsVrActive)
			{
				if (cachedVrShimmerShader == null)
				{
					var shader = LoadShaderFromBundle(VrShimmerShaderName, VrShimmerBundleFileName);
					if (shader != null && shader.isSupported)
						cachedVrShimmerShader = shader;
				}
				shimmerShader = cachedVrShimmerShader;
				if (shimmerShader == null && !vrShimmerFailureLogged)
				{
					vrShimmerFailureLogged = true;
					TE3Log.Write("ДЫМ", "марево VR: совместимый шейдер недоступен, дым остаётся включён");
				}
				else if (shimmerShader != null && !vrShimmerLogged)
				{
					vrShimmerLogged = true;
					TE3Log.Write("ДЫМ", "марево VR: " + shimmerShader.name
						+ ", стереорендер=" + XRSettings.stereoRenderingMode);
				}
			}
			else
			{
				if (!shimmerSearchDone || cachedShimmerShader == null)
				{
					shimmerSearchDone = true;
					cachedShimmerShader = LoadShimmerShaderFromBundle();
				}
				shimmerShader = cachedShimmerShader;
			}
			if (shimmerShader == null)
			{
				return;
			}
			shimmerOk = true;
			CreateShimmer();
		}

		private static Shader LoadShimmerShaderFromBundle()
		{
			Shader shader = LoadShaderFromBundle(ShimmerShaderName);
			if (shader != null)
			{
				shimmerFailureLogged = false;
				TE3Log.Write("ДЫМ", "шиммер: шейдер взят из бандла");
			}
			else if (!shimmerFailureLogged)
			{
				shimmerFailureLogged = true;
				TE3Log.Write("ДЫМ", "шиммер: шейдер heatshimmer в бандле не найден —"
					+ " шиммер выключен, дым работает");
			}
			return shader;
		}

		private void CreateShimmer()
		{
			if (stacks.Count == 0)
			{
				return;
			}
			if (shimmerMat == null)
			{
				shimmerMat = new Material(shimmerShader)
				{
					name = "TE3ExhaustShimmerMat"
				};
				// Очередь 3010, как у М62 (поверх дыма): марево искажает в том
				// числе и сам столб. 2990 из TurboTurbo в нашей связке прятало
				// марево под дым — его и не было видно.
				shimmerMat.renderQueue = 3010;
				pStrength = shimmerMat.HasProperty(PropIdStrength);
				pRadius = shimmerMat.HasProperty(PropIdEffectRadius);
				pAnimTime = shimmerMat.HasProperty(PropIdAnimTime);
				pFreq = shimmerMat.HasProperty(PropIdFreq);
			}
			for (int s = 0; s < stacks.Count; s++)
			{
				CreateStackShimmer(stacks[s]);
			}
			shimmerEmitOk = true;
			TE3Log.Write("ДЫМ", "шиммер создан: излучателей=" + stacks.Count);
		}

		private void CreateStackShimmer(ExhaustStack stack)
		{
			if (stack == null || stack.mouth == null || stack.shimmer != null)
			{
				return;
			}
			GameObject go = new GameObject("TE3ExhaustShimmer");
			go.transform.SetParent(transform, false);
			go.transform.localPosition = transform.InverseTransformPoint(stack.mouth.position) + new Vector3(0f, 0.2f, -0.05f);
			go.transform.localRotation = Quaternion.Euler(-90f, 0f, 0f);
			ParticleSystem ps = go.AddComponent<ParticleSystem>();
			ParticleSystem.MainModule main = ps.main;
			main.maxParticles = 200;
			// Плавучесть скоростью вместо гравитации (TurboTurbo): марево
			// ровно всплывает, а не болтается на минусовой гравитации.
			main.gravityModifier = 0f;
			if (simSpace != null)
			{
				main.simulationSpace = ParticleSystemSimulationSpace.Custom;
				main.customSimulationSpace = simSpace;
			}
			else
			{
				// Смещение мира не найдено: ToSim/ToSimDir дают
				// ЛОКАЛЬНЫЕ координаты — значит пространство
				// симуляции должно быть Local, а не World: иначе
				// дым рождается у начала координат мира.
				main.simulationSpace = ParticleSystemSimulationSpace.Local;
				main.customSimulationSpace = null;
			}
			ParticleSystem.SizeOverLifetimeModule sol = ps.sizeOverLifetime;
			sol.enabled = true;
			sol.size = new ParticleSystem.MinMaxCurve(1f, BakeSizeCurve(0.8f, 4.8f, 1f));
			ParticleSystem.ColorOverLifetimeModule col = ps.colorOverLifetime;
			col.enabled = true;
			col.color = new ParticleSystem.MinMaxGradient(BakeAlphaDecay(0.15f, 4f));
			ParticleSystem.LimitVelocityOverLifetimeModule lv = ps.limitVelocityOverLifetime;
			lv.enabled = true;
			lv.space = ParticleSystemSimulationSpace.Local;
			lv.limit = 25f;
			lv.dampen = 0f;
			lv.drag = 0.8f;
			lv.multiplyDragByParticleSize = false;
			lv.multiplyDragByParticleVelocity = true;
			ParticleSystem.VelocityOverLifetimeModule vv = ps.velocityOverLifetime;
			vv.enabled = true;
			vv.space = ParticleSystemSimulationSpace.Local;
			vv.x = 0f;
			vv.y = 0.65f;
			vv.z = 0f;
			ParticleSystem.EmissionModule emission = ps.emission;
			emission.enabled = false;
			ParticleSystemRenderer renderer = go.GetComponent<ParticleSystemRenderer>();
			renderer.sortMode = ParticleSystemSortMode.YoungestInFront;
			renderer.material = shimmerMat;
			stack.shimmer = ps;
			ps.Play();
		}

		private static Gradient BakeAlphaDecay(float holdFraction, float decayK)
		{
			holdFraction = Mathf.Clamp01(holdFraction);
			List<GradientAlphaKey> keys = new List<GradientAlphaKey>
			{
				new GradientAlphaKey(1f, 0f)
			};
			int count = 7;
			if (holdFraction > 0f)
			{
				keys.Add(new GradientAlphaKey(1f, holdFraction));
				count--;
			}
			if (holdFraction < 1f)
			{
				for (int i = 1; i <= count; i++)
				{
					float t = (float)i / (float)count;
					float k = decayK;
					float normalized = holdFraction + (1f - holdFraction) * t;
					keys.Add(new GradientAlphaKey((1f - t * t) / ((1f + k * t) * (1f + k * t)), normalized));
				}
			}
			Gradient gradient = new Gradient();
			gradient.SetKeys(new GradientColorKey[]
			{
				new GradientColorKey(Color.white, 0f),
				new GradientColorKey(Color.white, 1f)
			}, keys.ToArray());
			return gradient;
		}

		private static Transform ResolveOriginShiftSpace()
		{
			if (originShiftResolved)
			{
				return cachedOriginShift;
			}
			originShiftResolved = true;
			string[] candidates = new string[]
			{
				"WorldStreamer.WorldMover",
				"WorldMover"
			};
			for (int i = 0; i < candidates.Length; i++)
			{
				Type type = Type.GetType(candidates[i] + ", WorldStreamer", false);
				if (type == null)
				{
					continue;
				}
				PropertyInfo propertyInfo = type.GetProperty("OriginShiftParent", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
				if (propertyInfo == null)
				{
					continue;
				}
				cachedOriginShift = propertyInfo.GetValue(null, null) as Transform;
				return cachedOriginShift;
			}
			return null;
		}

		private void SuppressTurboTurbo()
		{
			if (!turboChecked)
			{
				turboChecked = true;
				try
				{
					turboPresent = AppDomain.CurrentDomain.GetAssemblies().Any((Assembly a) => a.GetName().Name == TurboTurboAssemblyName);
				}
				catch (Exception)
				{
					turboPresent = false;
				}
				if (!turboPresent)
				{
					TE3Log.Write("ДЫМ", "TurboTurbo не стоит — душить некого");
				}
			}
			if (!turboPresent || turboSuppressed)
			{
				return;
			}
			turboRetryTime += Time.deltaTime;
			if (turboRetryTime > 3f)
			{
				turboSuppressed = true;
				TE3Log.Write("ДЫМ", "хост TurboTurbo на секции не найден (сдался)");
				return;
			}
			Type hostType = null;
			try
			{
				Assembly assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault((Assembly a) => a.GetName().Name == TurboTurboAssemblyName);
				hostType = assembly != null ? assembly.GetType(TurboHostTypeName) : null;
			}
			catch (Exception)
			{
				hostType = null;
			}
			if (hostType == null)
			{
				return;
			}
			Component host = GetComponent(hostType);
			if (host == null)
			{
				return;
			}
			Transform[] children = GetComponentsInChildren<Transform>(true);
			for (int i = 0; i < children.Length; i++)
			{
				Transform child = children[i];
				if (child != null && child.name.StartsWith("TurboTurbo.", StringComparison.Ordinal))
				{
					Object.Destroy(child.gameObject);
				}
			}
			Object.Destroy(host);
			turboSuppressed = true;
			TE3Log.Write("ДЫМ", "TurboTurbo на секции придушен");
		}

		private float ReadPort(FastPort port)
		{
			return port != null ? port.Get() : 0f;
		}

		// Если ассеты нашлись поздно (бандл не открылся на старте),
		// раз в 10 секунд повторяем поиск и переводим уже привязанные
		// стеки с запасного пути на полный пайплайн. Ветка TT в
		// ConfigureSmokePm от originalPs не зависит — перевод живой
		// системы безопасен, материал меняется на ходу.
		private void RetryAssetsAndUpgrade()
		{
			bool allowTurboSmoke = !IsVrActive;
			if ((customSmoke || !allowTurboSmoke) && shimmerOk)
			{
				return;
			}
			if (Time.time < assetsRetryTime)
			{
				return;
			}
			assetsRetryTime = Time.time + 10f;
			if (!customSmoke && allowTurboSmoke)
			{
				FindSmokeAssets();
				if (customSmoke)
				{
					int upgraded = 0;
					for (int i = 0; i < stacks.Count; i++)
					{
						ExhaustStack stack = stacks[i];
						if (stack != null && !stack.custom && stack.smoke != null)
						{
							ConfigureSmokePm(stack.smoke, null);
							stack.custom = true;
							upgraded++;
						}
					}
					TE3Log.Write("ДЫМ", "ассеты нашлись поздно — дым переведён на TT: " + upgraded);
				}
			}
			if (!shimmerOk)
			{
				FindShimmer();
			}
		}

		private void Update()
		{
			if (!bound || behavior == null)
			{
				SuppressTurboTurbo();
				return;
			}
			SuppressTurboTurbo();
			RetryAssetsAndUpgrade();
			bool enabledFx = Main.Settings == null || Main.Settings.ExhaustEffectsEnabled;
			if (!enabledFx)
			{
				for (int i = 0; i < stacks.Count; i++)
				{
					ExhaustStack stack = stacks[i];
					if (stack == null)
					{
						continue;
					}
					if (stack.smoke != null && stack.smoke.isPlaying)
					{
						stack.smoke.Pause();
					}
					if (stack.shimmer != null && stack.shimmer.isPlaying)
					{
						stack.shimmer.Pause();
					}
				}
				return;
			}
			TickSmoke();
			TickShimmer();
		}

		private void TickSmoke()
		{
			if (stacks.Count == 0)
			{
				return;
			}
			float deltaTime = Time.deltaTime;
			Rigidbody rb = cachedRb;
			if (rb == null && trainCar != null)
			{
				cachedRb = trainCar.GetComponent<Rigidbody>();
				rb = cachedRb;
			}
			if (rb == null)
			{
				rb = trainCar.GetComponentInParent<Rigidbody>();
			}
			float speed = rb != null ? rb.velocity.magnitude : 0f;
			Vector3 locoVel = rb != null ? rb.velocity : Vector3.zero;
			float speedNorm = Mathf.Clamp01(speed / 15f);
			bool engineOn = ReadPort(engineOnPort) > 0.5f;
			float rpmNorm = Mathf.Clamp01(ReadPort(rpmNormPort));
			float throttle = ReadPort(throttlePort);
			int notch = Mathf.Clamp(Mathf.RoundToInt(throttle * NotchCount), 0, NotchCount);
			float notchNorm = (float)notch / (float)NotchCount;
			float loadNorm = Mathf.Clamp01(behavior.SectionPowerW / RatedPowerW);
			float oilTemp = behavior.SectionOilTempC;
			float spoolTarget = engineOn ? notchNorm : 0f;
			float spoolRate = engineOn ? 0.28f : 0.15f;
			boost = Mathf.MoveTowards(boost, spoolTarget, spoolRate * deltaTime);
			if (engineOn && prevNotch >= 0 && notch > prevNotch)
			{
				int d = notch - prevNotch;
				kickPulse = Mathf.Min(1f, kickPulse + 0.28f * (float)d);
			}
			prevNotch = notch;
			kickPulse *= Mathf.Exp(-deltaTime / 0.7f);
			float richness = Mathf.Clamp01(notchNorm - boost);
			float lambda = Te3ExhaustSmokeModel.CleanExhaustLambdaReference * (1f - 1.8f * richness) * Mathf.Lerp(1f, 0.68f, notchNorm);
			lambda = Mathf.Max(0.42f, lambda);
			lambda *= 1f - 0.5f * kickPulse;
			float warmth = 0.35f + Mathf.InverseLerp(0f, 55f, oilTemp) * 0.65f;
			float heat = 0f;
			if (engineOn)
			{
				heat = Mathf.Clamp01(0.1f + (rpmNorm * 0.65f + loadNorm * 0.2f) * warmth);
			}
			TE3ModSettings st = Main.Settings;
			float tSoot = st != null ? st.ExhaustSootScale : 0.09f;
			float tWidth = st != null ? st.ExhaustSmokeWidth : 0.11f;
			float tDensity = st != null ? st.ExhaustSmokeDensity : 0.06f;
			float tKick = st != null ? st.ExhaustSmokeKick : 0.18f;
			float tDuration = st != null ? st.ExhaustSmokeDuration : 0.09f;
			float tHeavy = st != null ? st.ExhaustSmokeHeaviness : 0.13f;
			float sootPhys = ExhMap(tSoot, 0.6f, 2.2f);
			float widthPhys = ExhMap(tWidth, 1f, 3.2f);
			float densityPhys = ExhMap(tDensity, 0.7f, 3.5f);
			float kickPhys = ExhMap(tKick, 0f, 6f);
			float durationPhys = ExhMap(tDuration, 1f, 4f);
			float heavyPhys = ExhMap(tHeavy, 0f, 1f);
			float autoTarget = Mathf.Clamp01((1.15f - lambda) / 0.8f);
			autoHeavy = Mathf.MoveTowards(autoHeavy, autoTarget, deltaTime * 0.5f);
			float heavyTarget = Mathf.Clamp(heavyPhys + autoHeavy * 0.6f, 0f, 0.85f);
			heavySmoothed = Mathf.MoveTowards(heavySmoothed, heavyTarget, deltaTime * 1.2f);
			float heavyNorm = heavySmoothed;
			// Тяжесть ползунком — в гравитацию (столб оседает). Плавучесть
			// постоянная 0,1 (TurboTurbo). Настройки каждокадровые —
			// разом на все трубы секции.
			for (int s = 0; s < stacks.Count; s++)
			{
				ExhaustStack stack = stacks[s];
				if (stack == null || stack.smoke == null)
				{
					continue;
				}
				// Параметры модулей пишем ТОЛЬКО при изменении:
				// каждая запись — пересчёт модуля в нативном
				// коде, а на двух секциях это было дважды в кадре
				// (120–144 операции в секунду). new MinMaxCurve — ещё и
				// аллокация каждый кадр.
				ExhaustDynamic dyn = stack.dynamic;
				if (dyn == null)
				{
					dyn = new ExhaustDynamic();
					stack.dynamic = dyn;
				}
				float curGravity = 0.3f * heavyNorm;
				if (!Mathf.Approximately(curGravity, dyn.gravity))
				{
					dyn.gravity = curGravity;
					ParticleSystem.MainModule mainModule = stack.smoke.main;
					mainModule.gravityModifier = curGravity;
				}
				float nBase = 1.25f * speedNorm;
				float sx = nBase * (1f + 0.4f * heavyNorm);
				float sy = nBase * (1f - 0.35f * heavyNorm);
				float sz = nBase * (1f + 0.4f * heavyNorm);
				if (!Mathf.Approximately(sx, dyn.sx) || !Mathf.Approximately(sy, dyn.sy)
					|| !Mathf.Approximately(sz, dyn.sz))
				{
					dyn.sx = sx;
					dyn.sy = sy;
					dyn.sz = sz;
					ParticleSystem.NoiseModule noise = stack.smoke.noise;
					noise.separateAxes = true;
					noise.strengthX = sx;
					noise.strengthY = sy;
					noise.strengthZ = sz;
				}

			}
			model.Update(lambda, rpmNorm, heat, loadNorm, engineOn, deltaTime);
			float rate = 0f;
			if (engineOn)
			{
				rate = Mathf.Lerp(15f, 75f, heat);
			}
			rate *= (1f + kickPhys * kickPulse) * densityPhys;
			emitAccumulator += rate * deltaTime;
			int n = (int)emitAccumulator;
			if (n > 0 && stacks.Count > 0)
			{
				emitAccumulator -= (float)n;
				n = Mathf.Min(n, 30);
				float exitSpeed = Te3ExhaustVelocity.Calculate(heat);
				// В TT-пути альфа кодирует плотность столба
				// для шейдера — нельзя множить её на ползунок
				// «Сажа»: это ломает кодировку и освещение.
				// Ползунок действует только на цвет (RGB).
				Color baseColor;
				if (customSmoke)
				{
					baseColor = EncodeDensityColor(model.Color, rate);
					baseColor.r = Mathf.Clamp01(baseColor.r * sootPhys);
					baseColor.g = Mathf.Clamp01(baseColor.g * sootPhys);
					baseColor.b = Mathf.Clamp01(baseColor.b * sootPhys);
				}
				else
				{
					baseColor = model.Color;
					baseColor.a = Mathf.Clamp01(baseColor.a * sootPhys);
				}
				// Суммарный темп делим по трубам по кругу: общий выхлоп
				// секции распределяется между стеками.
				for (int i = 0; i < n; i++)
				{
					ExhaustStack stack = NextEmissionStack(ref nextSmokeStack);
					if (stack == null || stack.smoke == null || stack.mouth == null)
					{
						continue;
					}
					ParticleSystem.EmitParams ep = default(ParticleSystem.EmitParams);
					// Сдвиг назад на vel*dt (TurboTurbo): частицы не комкуются
					// у среза трубы на малых скоростях выхода.
					Vector3 forward = stack.mouth.forward;
					Vector3 vel = forward * (exitSpeed * Random.Range(0.85f, 1.15f)) + Random.insideUnitSphere * (0.15f + 0.5f * speedNorm) + locoVel;
					ep.velocity = ToSimDir(stack.smoke, vel);
					ep.position = ToSim(stack.smoke, stack.mouth.position) - ep.velocity * deltaTime;
					ep.startSize = Random.Range(0.39f / 1.29f, 0.39f * 1.29f) * widthPhys * (1f + 0.25f * heavyNorm);
					ep.startColor = baseColor;
					ep.startLifetime = 4.5f * Random.Range(0.9f, 1.1f) * Mathf.Lerp(1f, 0.3f, speedNorm) * Mathf.Lerp(1f, 0.85f, heavyNorm) * durationPhys;
					ep.rotation = Random.Range(0f, 360f);
					ep.angularVelocity = Random.Range(-20f, 20f);
					stack.smoke.Emit(ep, 1);
				}
			}
			for (int s = 0; s < stacks.Count; s++)
			{
				ExhaustStack stack = stacks[s];
				if (stack != null && stack.smoke != null && !stack.smoke.isPlaying)
				{
					stack.smoke.Play();
				}
			}
		}

		private void TickShimmer()
		{
			if (!shimmerOk || shimmerMat == null || stacks.Count == 0)
			{
				return;
			}
			float deltaTime = Time.deltaTime;
			Rigidbody rb = cachedRb;
			if (rb == null && trainCar != null)
			{
				cachedRb = trainCar.GetComponent<Rigidbody>();
				rb = cachedRb;
			}
			if (rb == null)
			{
				rb = trainCar.GetComponentInParent<Rigidbody>();
			}
			float speed = rb != null ? rb.velocity.magnitude : 0f;
			Vector3 locoVel = rb != null ? rb.velocity : Vector3.zero;
			float speedNorm = Mathf.Clamp01(speed / 15f);
			bool engineOn = ReadPort(engineOnPort) > 0.5f;
			float rpmNorm = Mathf.Clamp01(ReadPort(rpmNormPort));
			float heat = 0f;
			if (engineOn)
			{
				float oilTemp = behavior.SectionOilTempC;
				float warmth = 0.35f + Mathf.InverseLerp(0f, 55f, oilTemp) * 0.65f;
				float loadNorm = Mathf.Clamp01(behavior.SectionPowerW / RatedPowerW);
				heat = Mathf.Clamp01(0.1f + (rpmNorm * 0.65f + loadNorm * 0.2f) * warmth);
			}
			bool on = engineOn && heat > 0.05f;
			for (int s = 0; s < stacks.Count; s++)
			{
				ExhaustStack stack = stacks[s];
				if (stack == null || stack.shimmer == null)
				{
					continue;
				}
				if (on != stack.shimmer.isPlaying)
				{
					if (on)
					{
						stack.shimmer.Play();
					}
					else
					{
						stack.shimmer.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
					}
				}
			}
			if (on && shimmerEmitOk)
			{
				float rate = Mathf.Lerp(5f, 10f, heat);
				shimmerAccumulator += rate * deltaTime;
				int n = (int)shimmerAccumulator;
				if (n > 0 && stacks.Count > 0)
				{
					shimmerAccumulator -= (float)n;
					n = Mathf.Min(n, 18);
					float exitSpeed = Te3ExhaustVelocity.Calculate(heat);
					for (int i = 0; i < n; i++)
					{
						ExhaustStack stack = NextEmissionStack(ref nextShimmerStack);
						if (stack == null || stack.shimmer == null)
						{
							continue;
						}
						ParticleSystem.EmitParams ep = default(ParticleSystem.EmitParams);
						Vector3 forward = stack.shimmer.transform.forward;
						Vector3 vel = forward * (exitSpeed * Random.Range(0.85f, 1.15f)) + Random.insideUnitSphere * (0.15f + 0.5f * speedNorm) + locoVel;
						ep.velocity = ToSimDir(stack.shimmer, vel);
						ep.position = ToSim(stack.shimmer, stack.shimmer.transform.position) - ep.velocity * deltaTime;
						ep.startSize = 0.8f;
						ep.startColor = Color.white;
						ep.startLifetime = 1.5f * Random.Range(0.9f, 1.1f) * Mathf.Lerp(1f, 0.6f, speedNorm);
						stack.shimmer.Emit(ep, 1);
					}
				}
				TE3ModSettings stt = Main.Settings;
				// Пол силы 0,1 + рабочий ход (TurboTurbo): марево не гаснет
				// полностью на холостых, частота анимации 6.
				float strength = stt != null ? ExhMap(stt.ExhaustShimmerStrength, 0.002f, 0.1f) : 0.012f;
				animTime += deltaTime * Mathf.Lerp(0.5f, 2f, heat);
				if (animTime > 10000f)
				{
					animTime -= 10000f;
				}
				float effStrength = Mathf.Lerp(0.1f, 1f, heat) * strength;
				if (pStrength)
				{
					shimmerMat.SetFloat(PropIdStrength, effStrength);
				}
				if (pRadius)
				{
					shimmerMat.SetFloat(PropIdEffectRadius, Mathf.Lerp(0.8f, 1f, heat));
				}
				if (pAnimTime)
				{
					shimmerMat.SetFloat(PropIdAnimTime, animTime);
				}
				if (pFreq)
				{
					shimmerMat.SetFloat(PropIdFreq, 6f);
				}
			}
		}

		private ExhaustStack NextEmissionStack(ref int nextStack)
		{
			ExhaustStack stack = stacks[nextStack];
			nextStack = (nextStack + 1) % stacks.Count;
			return stack;
		}

		private Vector3 ToSim(ParticleSystem emitter, Vector3 worldPos)
		{
			return (simSpace != null ? simSpace : emitter.transform).InverseTransformPoint(worldPos);
		}

		private Vector3 ToSimDir(ParticleSystem emitter, Vector3 worldDir)
		{
			return (simSpace != null ? simSpace : emitter.transform).InverseTransformDirection(worldDir);
		}
	}
}
