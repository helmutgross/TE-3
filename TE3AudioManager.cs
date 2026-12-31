using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;

namespace TE3Logic
{
	// Грузит wav-файлы крана 395 из корня мода (те же имена, что у М62-130,
	// чтобы можно было просто скопировать звуки).
	public class TE3AudioManager : MonoBehaviour
	{
		private static readonly Dictionary<string, AudioClip> clips = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);

		// Ключ -> варианты имени файла (регистр в Linux/Proton важен).
		private static readonly KeyValuePair<string, string[]>[] catalog =
		{
			Clip("compressorClip", "compressor.wav", "compressor.WAV"),
			Clip("click395Clip", "395_click.wav", "395_click1.wav"),
			Clip("hiss395Clip", "395_hiss.wav"),
			Clip("charge395Clip", "395_charge.wav"),
			Clip("click254Clip", "254.wav"),
			Clip("blowdownClip", "blowdown.wav"),
			Clip("reverserClip", "reverser.wav"),
			Clip("cont753Clip", "cont753.wav"),
			Clip("cont565Clip", "565.wav"),
			Clip("cont8601Clip", "8601.wav"),
			Clip("cont604Clip", "604.wav")
		};

		public static AudioClip compressorClip { get { return Get("compressorClip"); } }
		public static AudioClip click395Clip { get { return Get("click395Clip"); } }
		public static AudioClip hiss395Clip { get { return Get("hiss395Clip"); } }
		public static AudioClip charge395Clip { get { return Get("charge395Clip"); } }
		public static AudioClip click254Clip { get { return Get("click254Clip"); } }
		public static AudioClip blowdownClip { get { return Get("blowdownClip"); } }
		public static AudioClip reverserClip { get { return Get("reverserClip"); } }
		public static AudioClip cont753Clip { get { return Get("cont753Clip"); } }
		public static AudioClip cont565Clip { get { return Get("cont565Clip"); } }
		public static AudioClip cont8601Clip { get { return Get("cont8601Clip"); } }
		public static AudioClip cont604Clip { get { return Get("cont604Clip"); } }

		// При выгрузке мода (hot-reload) клипы должны освободиться:
		// статический словарь без очистки держал их до
		// перезагрузки игры (Resources.UnloadUnusedAssets не
		// забирает объекты с живой ссылкой в статике).
		private void OnDestroy()
		{
			lock (clips)
			{
				foreach (KeyValuePair<string, AudioClip> kv in clips)
				{
					if (kv.Value != null)
					{
						UnityEngine.Object.Destroy(kv.Value);
					}
				}
				clips.Clear();
			}
		}

		private void Start()
		{
			TE3Log.Write("AUDIO", "Папка мода: " + Main.mod.Path);
			for (int i = 0; i < catalog.Length; i++)
			{
				StartCoroutine(LoadClip(catalog[i].Key, catalog[i].Value));
			}
			StartCoroutine(ReportMissing());
		}

		// Список того, что не загрузилось, — отдельным сообщением в конце,
		// чтобы в логе не потерялось среди остального.
		private IEnumerator ReportMissing()
		{
			yield return new WaitForSeconds(3f);
			int missing = 0;
			for (int i = 0; i < catalog.Length; i++)
			{
				AudioClip clip = Get(catalog[i].Key);
				if (clip == null)
				{
					missing++;
					TE3Log.Write("AUDIO", "НЕ ЗАГРУЖЕН " + catalog[i].Key + " (" + string.Join(", ", catalog[i].Value) + ")");
				}
				else
				{
					TE3Log.Write("AUDIO", "Клип " + catalog[i].Key + " загружен: "
						+ clip.length.ToString("F2") + " с, " + clip.channels + " кан.");
				}
			}
			TE3Log.Write("AUDIO", missing == 0
				? "Все клипы звуков загружены."
				: "Не загружено клипов: " + missing + " из " + catalog.Length);
			TE3Log.Flush();
		}

		private static KeyValuePair<string, string[]> Clip(string key, params string[] names)
		{
			return new KeyValuePair<string, string[]>(key, names);
		}

		private static AudioClip Get(string key)
		{
			AudioClip clip;
			return clips.TryGetValue(key, out clip) ? clip : null;
		}

		private IEnumerator LoadClip(string key, string[] names)
		{
			for (int i = 0; i < names.Length; i++)
			{
				string path = "file:///" + Main.mod.Path + names[i];
				using (UnityWebRequest uwr = UnityWebRequestMultimedia.GetAudioClip(path, AudioType.WAV))
				{
					yield return uwr.SendWebRequest();
					if (string.IsNullOrEmpty(uwr.error))
					{
						AudioClip clip = DownloadHandlerAudioClip.GetContent(uwr);
						clips[key] = clip;
						if (clip == null)
						{
							TE3Log.Write("AUDIO", "Файл " + names[i] + " скачался, но Unity вернула пустой клип.");
							continue;
						}
						TE3Log.Write("AUDIO", "Загружен " + key + " <- " + names[i]
							+ ": " + clip.length.ToString("F2") + " c, " + clip.channels + " кан., "
							+ clip.frequency + " Гц, loadState=" + clip.loadState);
						if (key == "click395Clip" || key == "click254Clip")
						{
							// Клик должен быть слышен без усиления — если клип
							// нормально грузился, но его не слышно, проблема в
							// источнике (громкость/микшер/расстояние).
							TE3Log.Write("AUDIO", "  клип щелчка не должен быть слишком тихим сам по себе.");
						}
						yield break;
					}
					TE3Log.Write("AUDIO", "Ошибка загрузки " + names[i] + ": " + uwr.error);
				}
			}
			TE3Log.Write("AUDIO", "Клип " + key + " не загружен.");
		}
	}
}
