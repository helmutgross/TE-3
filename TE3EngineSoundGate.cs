using System.Collections.Generic;
using UnityEngine;
using DV.Simulation.Ports;
using LocoSim.Implementations;

namespace TE3Logic
{
	// Держит звук работы дизеля молчащим, пока играет клип запуска.
	//
	// Зачем. Клип запуска — это один длинный одноразовый звук
	// ("ZapuskD100", 13.65 с). Слой EngStart в префабе читает
	// de.IGNITION_EXT_IN. Здесь прокрутка служит для приглушения
	// остальных слоёв.
	// Звук же работы — четыре слоя LayeredAudio, висящих на
	// de.RPM_NORMALIZED, и они нарастают по оборотам: стартер за ~1.7 с
	// раскручивает двигатель до холостых, и звук работы въезжает на
	// полную уже к третьей секунде, то есть ложится поверх всего клипа
	// запуска. Замер это показал: звук работы заговаривался на 0.23 с.
	//
	// По началу прокрутки запоминаем момент и приглушаем
	// эти слои до нуля, а на отметке RunSoundAt плавно отпускаем. После
	// этого слои больше не трогаем и звук живёт как обычно.
	//
	// Почему так можно без правки префаба. LayeredAudio считает громкость
	// как volumeCurve.Evaluate(level) * masterVolume, и поле MasterVolume
	// — обычный множитель, который не затирается ни Set(), ни
	// SetVolume(). Его сеттер вдобавок ставит внутренний флаг isDirty,
	// чтобы следующий Set() пересчитал слои с новым множителем. То есть
	// мы не конфликтуем с LayeredAudioPortReader: он применяет тот же
	// множитель, просто к тому же результату.
	public class TE3EngineSoundGate : MonoBehaviour
	{
		// Порт звука работы. Сравнение строгое, не по подстроке: по
		// подстроке "RPM" сюда попадает traction.WHEEL_RPM_EXT_IN, а это
		// звуки скоростера и тягового электродвигателя — их глушить нельзя.
		public const string EnginePort = "de.RPM_NORMALIZED";
		private const string ProgressPort = "de.IGNITION_IN_PROGRESS";
		private static readonly string[] RpmNormPorts = { EnginePort };

		// Требование: звук работы начинается на 11.20 с от нажатия.
		public const float RunSoundAt = 11.20f;

		// Длительность нарастания в конце. Короткий, чтобы стык с концом
		// клипа запуска не дал щелчка, но и не съел ощущение мгновенного
		// «двигатель ожил».
		private const float FadeSeconds = 0.35f;

		private const float ProgressThreshold = 0.001f;

		// Защита от дребезга кнопки: пуск не может начаться чаще.
		private const float MinRearmSeconds = 0.5f;

		private class Gate
		{
			public LayeredAudio audio;
			public float masterVolume;
			public string path;
		}

		private class Pristine
		{
			public LayeredAudio audio;
			public float volume;
		}

		private TrainCar car;
		private Port progressPort;
		private FastPort rpmNormPort;
		private bool portsReady;

		private readonly List<Gate> gates = new List<Gate>();

		// Родная громкость каждого слоя, снятая ОДИН раз — при первой
		// встрече. Повторно брать layered.MasterVolume нельзя: пока гейт
		// держит тишину, оно равно нулю, и следующая пересборка записала
		// бы ноль как «родную» громкость. Тогда отпускание умножало бы ноль
		// на единицу, слои после отпускания больше не трогаются — и звук
		// работы молчит до конца сессии.
		//
		// Именно это и происходило. InteriorLoaded приходит при каждом
		// входе и выходе из кабины, то есть пересборка почти всегда
		// попадала в заглушенное состояние: гейт готов → заглушил →
		// игрок вышел из кабины → пересборка записала нули → отпустил →
		// ноль навсегда. Список живёт отдельно от gates и переживает
		// пересборку; мёртвые экземпляры вычищаются.
		private readonly List<Pristine> pristineVolumes = new List<Pristine>();

		private bool cranking;

		// Ворота закрыты, идёт отсчёт до RunSoundAt.
		private bool holding;
		private float holdAt = -100f;
		private float nextRecollect;

		// Текущий множитель тишины: 0 — звук работы и компрессор молчат,
		// 1 — всё играет как обычно. Отдаё наружу, потому что компрессор
		// живёт в TE3_395_Behavior и должен брать ровно тот же отсчёт от
		// той же кнопки пуска. Если у него будет своя копия этого таймера,
		// компрессор и звук работы разъедутся по времени на любой
		// нестыковке кадров.
		public float Gain
		{
			get { return holding ? CurrentLevel() : 1f; }
		}

		public static void Attach(TrainCar target)
		{
			if (target == null || target.GetComponent<TE3EngineSoundGate>() != null)
			{
				return;
			}
			target.gameObject.AddComponent<TE3EngineSoundGate>();
		}

		private void Start()
		{
			car = GetComponent<TrainCar>();
			if (car == null)
			{
				TE3Log.Write("AUDIO", "Гейт звука работы: на объекте нет TrainCar — отключён.");
				enabled = false;
				return;
			}
			car.InteriorLoaded += OnInteriorLoaded;
			TryBindPorts();
			StartCoroutine(Boot());
		}

		private void OnDestroy()
		{
			if (progressPort != null)
				progressPort.ValueUpdatedInternally -= OnStarterProgress;
			if (car != null)
			{
				car.InteriorLoaded -= OnInteriorLoaded;
			}
		}

		// sim и аудиопрефаб появляются не сразу, поэтому ждём и готовности
		// портов, и появления слоёв.
		private System.Collections.IEnumerator Boot()
		{
			yield return new WaitForSeconds(3f);
			float deadline = Time.unscaledTime + 60f;
			while (Time.unscaledTime < deadline)
			{
				TryBindPorts();
				if (portsReady)
				{
					Collect();
					if (gates.Count > 0)
					{
						break;
					}
				}
				yield return new WaitForSecondsRealtime(1f);
			}
			if (gates.Count == 0)
			{
				TE3Log.Write("AUDIO", "Гейт звука работы: слои на " + EnginePort
					+ " пока не найдены — продолжаем попытки реже.");
				// НЕ отключаемся навсегда: слои могут появиться позже
				// (пересборка поезда, догрузка интерьера). До
				// исправления гейт был мёртв навсегда: звук работы
				// ложился на клип пуска, компрессор — без гейта.
				yield return new WaitForSecondsRealtime(3f);
				StartCoroutine(Boot());
				yield break;
			}
			if (holding)
				Apply(CurrentLevel());
			TE3Log.Write("AUDIO", "Гейт звука работы готов: слоёв=" + gates.Count
				+ ", порт=" + EnginePort + ", звук работы на " + RunSoundAt.ToString("F2")
				+ " с, нарастание " + FadeSeconds.ToString("F2") + " с.");
			for (int i = 0; i < gates.Count; i++)
			{
				TE3Log.Write("AUDIO", "  гейт | " + gates[i].path
					+ " | своя громкость=" + gates[i].masterVolume.ToString("F3"));
			}
			TE3Log.Flush();
		}

		private void OnInteriorLoaded(GameObject interior)
		{
			// Событие приходит раньше, чем аудиопрефаб переподвешен к новому
			// интерьеру, поэтому в первый момент слоёв ещё нет. Если снять
			// список здесь, он останется пустым, а Update() при пустом
			// списке выходит сразу — гейт тихо перестанет работать до конца
			// сессии. Поэтому просто просим пересобрать список с задержкой.
			StartCoroutine(RecollectLater());
		}

		private System.Collections.IEnumerator RecollectLater()
		{
			for (int attempt = 0; attempt < 20; attempt++)
			{
				yield return new WaitForSecondsRealtime(0.5f);
				Collect();
				if (gates.Count > 0)
				{
					TE3Log.Write("AUDIO", "Гейт звука работы: слои пересобраны после смены интерьера, слоёв="
						+ gates.Count);
					if (holding)
					{
						Apply(CurrentLevel());
					}
					yield break;
				}
			}
			TE3Log.Write("AUDIO", "Гейт звука работы: после смены интерьера слои не появились — гейт не работает.");
		}

		private void TryBindPorts()
		{
			if (portsReady || car == null)
			{
				return;
			}
			FastPort progress;
			FastPort rpmNorm;
			if (!SimPortReader.TryGet(car, ProgressPort, out progress) || !(progress?.Target is Port starter))
			{
				return;
			}
			if (!SimPortReader.TryGet(car, RpmNormPorts[0], out rpmNorm) || rpmNorm == null)
			{
				return;
			}
			progressPort = starter;
			rpmNormPort = rpmNorm;
			portsReady = true;
			progressPort.ValueUpdatedInternally += OnStarterProgress;
			OnStarterProgress(progressPort.Value);
		}

		private void OnStarterProgress(float progress)
		{
			bool wasCranking = cranking;
			cranking = progress > ProgressThreshold;
			float now = Time.unscaledTime;
			if (!cranking || wasCranking || now - holdAt < MinRearmSeconds)
				return;
			holdAt = now;
			holding = true;
			Apply(0f);
			TE3Log.Write("AUDIO", "Прокрутка " + Te3Sections.Name(car)
				+ ": звук работы приглушён до " + RunSoundAt.ToString("F2") + " с.");
		}

		private void Collect()
		{
			gates.Clear();
			if (car == null)
			{
				return;
			}
			CollectFrom(car.transform, "вагон");
			if (car.interior != null)
			{
				CollectFrom(car.interior, "интерьер");
			}
		}

		private void CollectFrom(Transform root, string origin)
		{
			if (root == null)
			{
				return;
			}
			LayeredAudioPortReader[] readers;
			try
			{
				readers = root.GetComponentsInChildren<LayeredAudioPortReader>(true);
			}
			catch (System.Exception)
			{
				return;
			}
			for (int i = 0; i < readers.Length; i++)
			{
				LayeredAudioPortReader reader = readers[i];
				if (reader == null || reader.portId != EnginePort)
				{
					continue;
				}
				// LayeredAudioPortReader.Init берёт LayeredAudio с того же
				// объекта.
				LayeredAudio layered = reader.GetComponent<LayeredAudio>();
				if (layered == null || Contains(layered))
				{
					continue;
				}
				Gate gate = new Gate();
				gate.audio = layered;
				gate.masterVolume = PristineVolume(layered);
				gate.path = origin + "/" + PathOf(root, reader.transform);
				gates.Add(gate);
			}
		}

		// Родная громкость слоя: из кэша, а не из живого MasterVolume.
		private float PristineVolume(LayeredAudio audio)
		{
			// Мёртвые экземпляры: после смены интерьера прежние слои
			// уничтожены, и их ссылки в кэше больше не нужны.
			for (int i = pristineVolumes.Count - 1; i >= 0; i--)
			{
				if (pristineVolumes[i].audio == null)
				{
					pristineVolumes.RemoveAt(i);
				}
			}
			for (int i = 0; i < pristineVolumes.Count; i++)
			{
				if (pristineVolumes[i].audio == audio)
				{
					return pristineVolumes[i].volume;
				}
			}
			// Новый экземпляр: он свежий, из префаба, и его MasterVolume
			// ещё никто не заглушал.
			float value = audio.MasterVolume;
			if (value <= 0.0001f)
			{
				TE3Log.Write("AUDIO", "Гейт звука работы: [ВНИМАНИЕ] у слоя "
					+ PathName(audio) + " MasterVolume=0 — запоминаю как есть, "
					+ "звук работы не вернётся даже после отпускания. "
					+ "Проверь громкость слоя в префабе.");
			}
			Pristine entry = new Pristine();
			entry.audio = audio;
			entry.volume = value;
			pristineVolumes.Add(entry);
			return value;
		}

		private static string PathName(LayeredAudio audio)
		{
			return audio != null && audio.name != null ? audio.name : "<без имени>";
		}

		private bool Contains(LayeredAudio layered)
		{
			for (int i = 0; i < gates.Count; i++)
			{
				if (gates[i].audio == layered)
				{
					return true;
				}
			}
			return false;
		}

		private void Update()
		{
			if (!portsReady)
			{
				return;
			}
			float now0 = Time.unscaledTime;
			if (gates.Count == 0)
			{
				// Список мог опустеть из-за смены интерьера. Пробуем
				// пересобрать, но из Update не выходим: от нажатия кнопки
				// пуска зависит ещё и компрессор, который берёт Gain у
				// этого же гейта. Если бы мы тут вернулись, компрессор
				// перестал бы ждать отметки.
				if (now0 >= nextRecollect)
				{
					nextRecollect = now0 + 2f;
					Collect();
					if (gates.Count > 0)
					{
						TE3Log.Write("AUDIO", "Гейт звука работы: слои найдены заново, слоёв=" + gates.Count);
						if (holding)
						{
							Apply(CurrentLevel());
						}
					}
				}
			}
			float now = Time.unscaledTime;
			if (holding)
			{
				float level = CurrentLevel();
				Apply(level);
				if (level >= 1f)
				{
					holding = false;
					TE3Log.Write("AUDIO", "Гейт звука работы: отпущен на "
						+ (now - holdAt).ToString("F2") + " с, слои больше не трогаем.");
					ReportApplied();
					TE3Log.Flush();
				}
			}
		}

		// Фактические множители слоёв после отпускания. Без этой строки
		// про отпуск ничего не сказать: сообщение «отпущен» печаталось и
		// тогда, когда множители были нулевыми, и звук работы не появлялся.
		// Теперь в логе видно, что именно применено.
		private void ReportApplied()
		{
			if (gates.Count == 0)
			{
				TE3Log.Write("AUDIO", "  гейт | слоёв=0, звук работы не восстановлен.");
				return;
			}
			float level = rpmNormPort != null ? rpmNormPort.Get() : 0f;
			for (int i = 0; i < gates.Count; i++)
			{
				Gate gate = gates[i];
				float live = gate.audio != null ? gate.audio.MasterVolume : -1f;
				TE3Log.Write("AUDIO", "  гейт | " + gate.path
					+ " | эталон=" + gate.masterVolume.ToString("F3")
					+ " применено=" + live.ToString("F3")
					+ " norm=" + level.ToString("F3")
					+ (live < 0.0001f ? "  <-- ТИШИНА, сработает только правка префаба" : ""));
			}
		}

		private float CurrentLevel()
		{
			float elapsed = Time.unscaledTime - holdAt;
			if (elapsed < RunSoundAt)
			{
				return 0f;
			}
			if (elapsed >= RunSoundAt + FadeSeconds)
			{
				return 1f;
			}
			return Mathf.Clamp01((elapsed - RunSoundAt) / FadeSeconds);
		}

		private void Apply(float level)
		{
			if (rpmNormPort == null)
			{
				return;
			}
			// Текущее значение порта. SetVolume применяет множитель
			// masterVolume к этому уровню.
			float level0 = rpmNormPort.Get();
			for (int i = 0; i < gates.Count; i++)
			{
				Gate gate = gates[i];
				if (gate.audio == null)
				{
					continue;
				}
				gate.audio.MasterVolume = gate.masterVolume * level;
				// Без этого сеттера хватило бы только флага isDirty, то
				// есть изменения подхватил бы только следующий Set() от
				// ридера. А ридер зовёт Set() лишь при изменении порта, и
				// на холостых оборотах изменений нет — заглушенный
				// двигатель так и не ожил бы. Поэтому применяем сами.
				gate.audio.SetVolume(level0);
			}
		}

		private static string PathOf(Transform root, Transform t)
		{
			if (t == null)
			{
				return "<нет>";
			}
			System.Text.StringBuilder sb = new System.Text.StringBuilder(48);
			Transform cur = t;
			int guard = 0;
			while (cur != null && cur != root && guard < 24)
			{
				if (sb.Length > 0)
				{
					sb.Insert(0, '/');
				}
				sb.Insert(0, cur.name);
				cur = cur.parent;
				guard++;
			}
			return sb.Length > 0 ? sb.ToString() : t.name;
		}
	}
}
