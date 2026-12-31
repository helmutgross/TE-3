using System;
using DV;
using DV.Simulation.Cars;
using DV.Utils;
using UnityEngine;
using UnityEngine.Audio;

namespace TE3Logic
{
	// Вал реверсора Cont_Rev в кабине: три положения по Z (240 нейтраль,
	// 185 вперёд, 126 назад) плюс однократный щелчок reverser.wav из папки
	// мода в момент перестановки рукоятки. Источник висит на самом вале,
	// дальше 3 м не слышно — соседняя кабина/снаружи звук не ловят.
	//
	// Следим за управляющим портом реверсора (тем же, что читают тяга и
	// KeepReverser), а не за мешем рукоятки: порт — единый источник правды,
	// он же корректен при снятой рукоятке и в мультиплеере.
	public class Te3ReverserShaft : MonoBehaviour
	{
		private const string LogTag = "РЕВЕРСОР";
		private const string ShaftName = "Cont_Rev";

		private static readonly string[] DriverReverserPortIds =
		{
			"reverser.Control_EXT_IN", "ext_reverser.EXT_IN", "reverser.EXT_IN"
		};

		// Значения реверсора DV: 1 вперёд, 0.5 нейтраль, 0 назад.
		private const float ForwardMin = 0.75f;
		private const float BackwardMax = 0.25f;

		// Поза вала: X/Y как в префабе, Z по положению рукоятки.
		private const float ShaftX = -90f;
		private const float ShaftY = 0f;
		private const float NeutralZ = 240f;
		private const float ForwardZ = 185f;
		private const float BackwardZ = 126f;

		private const float SoundMinDistance = 0.5f;
		private const float SoundMaxDistance = 3f;
		// Плавность: барабан крутит электропневматический привод, а не рука
		// (вентиль ВПР + цилиндр), поэтому вал доворачивается за время хода
		// пневматики, а не мгновенно. Полный ход 240<->126 (114°) за
		// AnimSeconds, короткие перегоны — пропорционально быстрее.
		private const float AnimSeconds = 0.8f;
		private const float MaxTravelDeg = 114f;
		// Первые секунды после спавна/появления меша позиции встают молча:
		// порт в это время идёт от инициализации, а не от руки машиниста.
		private const float SilentSnapSeconds = 5f;
		private const float RetryInterval = 2f;

		private TrainCar car;
		private FastPort port;
		private FastPort vozduhPort;
		private bool portFound;
		private bool vozduhFound;
		private Transform shaft;
		private AudioSource clickSource;
		// -1 назад, 0 нейтраль, 1 вперёд; int.MinValue = ещё не вставали.
		private int zone = int.MinValue;
		private float currentZ = NeutralZ;
		private float targetZ = NeutralZ;
		private float setupAt = -1000f;
		private float nextTry;

		public static void Attach(TrainCar car)
		{
			if (car != null && car.GetComponent<Te3ReverserShaft>() == null)
			{
				car.gameObject.AddComponent<Te3ReverserShaft>();
			}
		}

		private void Awake()
		{
			car = GetComponent<TrainCar>();
		}

		private void Update()
		{
			if (car == null)
			{
				return;
			}
			if (car.loadedInterior == null)
			{
				// Игрок вышел из кабины: интерьер выгружен, ссылки протухли.
				shaft = null;
				clickSource = null;
				return;
			}
			if (shaft == null)
			{
				float now = Time.time;
				if (now < nextTry)
				{
					return;
				}
				nextTry = now + RetryInterval;
				TrySetup();
				if (shaft == null)
				{
					return;
				}
			}
			if (!portFound)
			{
				portFound = TryFindPort();
			}
			if (!HasAirPressure())
			{
				// Без давления воздуха пневмопривод реверсора не работает:
				// вал стоит на месте, лязга нет.
				return;
			}
			float value = portFound && port != null ? port.Get() : 0.5f;
			int want = value >= ForwardMin ? 1 : value <= BackwardMax ? -1 : 0;
			targetZ = want > 0 ? ForwardZ : want < 0 ? BackwardZ : NeutralZ;
			if (want != zone)
			{
				bool first = zone == int.MinValue;
				zone = want;
				if (first)
				{
					// Старт: встаём сразу, без анимации и без звука.
					currentZ = targetZ;
				}
				TE3Log.Write(LogTag, "рукоятка: " + ZoneName(want)
					+ " (EXT_IN=" + value.ToString("F2") + ")"
					+ (first ? " [старт]" : ""));
				if (!first && Time.time - setupAt >= SilentSnapSeconds)
				{
					// Щелчок — в момент перестановки рукоятки, вал
					// доворачивается уже под него.
					PlayClick();
				}
			}
			// Доворот вала к цели с постоянной угловой скоростью.
			float step = MaxTravelDeg / AnimSeconds * Time.deltaTime;
			currentZ = Mathf.MoveTowards(currentZ, targetZ, step);
			shaft.localEulerAngles = new Vector3(ShaftX, ShaftY, currentZ);
		}

		private void TrySetup()
		{
			Transform found = null;
			Transform[] all = car.loadedInterior.GetComponentsInChildren<Transform>(true);
			for (int i = 0; i < all.Length; i++)
			{
				if (all[i] != null && string.Equals(all[i].name, ShaftName,
					StringComparison.OrdinalIgnoreCase))
				{
					found = all[i];
					break;
				}
			}
			if (found == null)
			{
				return;
			}
			shaft = found;
			setupAt = Time.time;
			clickSource = shaft.gameObject.AddComponent<AudioSource>();
			clickSource.spatialBlend = 1f;
			clickSource.minDistance = SoundMinDistance;
			clickSource.maxDistance = SoundMaxDistance;
			clickSource.volume = 1f;
			clickSource.loop = false;
			clickSource.priority = 128;
			try
			{
				clickSource.outputAudioMixerGroup = CabGroup();
			}
			catch (Exception)
			{
			}
			TE3Log.Write(LogTag, "вал " + ShaftName + " найден, звук до "
				+ SoundMaxDistance + " м, клип "
				+ (TE3AudioManager.reverserClip != null ? "загружен" : "ещё грузится"));
		}

		private bool TryFindPort()
		{
			for (int i = 0; i < DriverReverserPortIds.Length; i++)
			{
				FastPort found;
				if (SimPortReader.TryGet(car, DriverReverserPortIds[i], out found)
					&& found != null)
				{
					port = found;
					TE3Log.Write(LogTag, "порт " + DriverReverserPortIds[i]
						+ " подключён");
					return true;
				}
			}
			return false;
		}

		private bool TryFindVozduh()
		{
			FastPort found;
			if (SimPortReader.TryGet(car, "Vozduh_Kontaktor.EXT_IN", out found)
				&& found != null)
			{
				vozduhPort = found;
				vozduhFound = true;
				TE3Log.Write(LogTag, "порт Vozduh_Kontaktor.EXT_IN подключён");
				return true;
			}
			return false;
		}

		private bool HasAirPressure()
		{
			if (!vozduhFound && !TryFindVozduh())
			{
				return false;
			}
			try
			{
				if (vozduhPort.Get() < 4.5f)
				{
					return false;
				}
			}
			catch (Exception)
			{
				return false;
			}
			return true;
		}

		private void PlayClick()
		{
			AudioClip clip;
			try
			{
				clip = TE3AudioManager.reverserClip;
			}
			catch (Exception)
			{
				clip = null;
			}
			if (clip == null || clickSource == null)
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
				// Источник volume=1, громкость — через volumeScale, как
				// у щелчков кранов 395/254.
				clickSource.PlayOneShot(clip, Mathf.Clamp(vol, 0f, 3f));
			}
			catch (Exception)
			{
			}
		}

		private static AudioMixerGroup CabGroup()
		{
			AudioManager audioManager = SingletonBehaviour<AudioManager>.Instance;
			return audioManager != null ? audioManager.cabGroup : null;
		}

		private static string ZoneName(int zone)
		{
			return zone > 0 ? "ВПЕРЁД" : zone < 0 ? "НАЗАД" : "НЕЙТРАЛЬ";
		}
	}
}
