using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace TE3Logic
{
	// Разведка систем тепловоза: холодильник (жалюзи, муфта, автоматика
	// регулирования) и управление переходом (ослабление поля ТЭД).
	//
	// Компонент ничего не пишет в порты и не двигает меши — только логирует:
	//
	//   1. Порты AvtomatReg/ZhLeft/ZhRight/ZhVerh/MuftaVent/UprPerehod.EXT_IN
	//      (и все похожие по имени в sim-секции): тип, значение, изменения.
	//      Нужно, чтобы увидеть реальные имена/значения в игре и поведение
	//      тумблеров до того, как на них построим логику.
	//
	//   2. Меши жалюзи za1..za31 (верхние), zz1..zz13 (левые), z1..z13
	//      (правые): путь в иерархии, локальные позиция/поворот/масштаб,
	//      смещение центра границ меша от точки поворота (transform) в
	//      локальных координатах. По этим данным подбирается ось и центр
	//      поворота — жалюзи должны ходить на 80° вокруг своей оси, и
	//      вращать меш вокруг transform'а без проверки смещения центра
	//      нельзя: створка уедет из гнезда.
	//
	// Вешается на каждую секцию ТЭ-3 из TrainCar.Start (как логгер звука).
	public class Te3CoolingProbe : MonoBehaviour
	{
		private const string LogTag = "ХОЛОД";

		// Порты, которые названы в задании — ищем точное имя.
		private static readonly string[] ExactPortIds =
		{
			"AvtomatReg.EXT_IN",
			"ZhRight.EXT_IN",
			"ZhLeft.EXT_IN",
			"ZhVerh.EXT_IN",
			"MuftaVent.EXT_IN",
			"UprPerehod.EXT_IN",
		};

		// Отлов альтернативных имён: если игра называет порт иначе
		// (Upr_Perehod, Zh_Lefter и т.п.), он попадёт в отчёт по подстроке.
		private static readonly string[] PortKeywords =
		{
			"avtomat", "regulir", "zhleft", "zhright", "zhverh",
			"mufta", "perehod", "vent",
		};

		private const int MaxMeshes = 31 + 13 + 13;
		private const int MaxKeywordPorts = 24;
		private const float PortPollInterval = 0.25f;
		private const float RetryInterval = 5f;
		private const int MaxAttempts = 120;

		private static int instanceCount;

		private TrainCar car;
		private string logTag;

		private readonly HashSet<string> expectedMeshes =
			new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		private readonly HashSet<string> loggedMeshes =
			new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		private readonly HashSet<string> loggedCandidates =
			new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, FastPort> trackedPorts =
			new Dictionary<string, FastPort>(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, float> lastPortValues =
			new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

		private int portAttempts;
		private int meshAttempts;
		private bool portsDone;
		private bool meshesDone;
		private float nextPortTry;
		private float nextMeshScan;
		private float nextPortPoll;

		private void Awake()
		{
			car = GetComponent<TrainCar>();
			logTag = LogTag + "#" + (++instanceCount);
			BuildExpectedMeshes();
		}

		private void Start()
		{
			TE3Log.Write(logTag, "разведка охлаждения/переходов: "
				+ Te3Sections.Describe(car));
			TE3Log.Write(logTag, "ждём sim-порты: " + string.Join(", ", ExactPortIds));
		}

#if DEBUG
		private void Update()
		{
			if (car == null)
			{
				return;
			}
			float now = Time.time;
			if (!portsDone && now >= nextPortTry)
			{
				nextPortTry = now + RetryInterval;
				ScanPorts();
			}
			if (trackedPorts.Count > 0 && now >= nextPortPoll)
			{
				nextPortPoll = now + PortPollInterval;
				PollPorts();
			}
			if (!meshesDone && now >= nextMeshScan)
			{
				nextMeshScan = now + RetryInterval;
				ScanMeshes();
			}
		}
#else
		private void Update()
		{
			// Инструмент разведки отключён в релизных сборках.
		}
#endif

		// ------------------------------------------------------------------
		// Порты
		// ------------------------------------------------------------------

		private void ScanPorts()
		{
			portAttempts++;
			int found = 0;
			StringBuilder missing = new StringBuilder();
			for (int i = 0; i < ExactPortIds.Length; i++)
			{
				string id = ExactPortIds[i];
				if (trackedPorts.ContainsKey(id))
				{
					found++;
					continue;
				}
				FastPort port;
				if (SimPortReader.TryGet(car, id, out port) && port != null)
				{
					Track(id, port);
					found++;
				}
				else
				{
					if (missing.Length > 0)
					{
						missing.Append(", ");
					}
					missing.Append(id);
				}
			}
			if (found == ExactPortIds.Length)
			{
				portsDone = true;
				TE3Log.Write(logTag, "все 6 портов найдены (попытка "
					+ portAttempts + ")");
			}
			else if (portAttempts == 1 || portAttempts % 12 == 0)
			{
				TE3Log.Write(logTag, "попытка " + portAttempts + ": найдено "
					+ found + "/6, нет: " + missing);
			}
			// Разовый обход всей карты портов по ключевым словам — ловим
			// альтернативные имена, если точных нет или игра называет иначе.
			if (portAttempts == 1 || portAttempts % 12 == 0)
			{
				Dictionary<string, FastPort> all = SimPortReader.GetAll(car);
				if (all != null)
				{
					int extras = 0;
					foreach (KeyValuePair<string, FastPort> pair in all)
					{
						if (trackedPorts.ContainsKey(pair.Key) || pair.Value == null)
						{
							continue;
						}
						if (MatchesKeyword(pair.Key) && extras < MaxKeywordPorts)
						{
							extras++;
							Track(pair.Key, pair.Value);
						}
					}
					TE3Log.Write(logTag, "обход карты портов (попытка "
						+ portAttempts + "): карта=" + all.Count
						+ ", добавлено по подстроке=" + extras);
				}
			}
		}

		private static bool MatchesKeyword(string portId)
		{
			for (int i = 0; i < PortKeywords.Length; i++)
			{
				if (portId.IndexOf(PortKeywords[i],
					StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
			}
			return false;
		}

		private void Track(string id, FastPort port)
		{
			trackedPorts[id] = port;
			float value = port.Get();
			lastPortValues[id] = value;
			TE3Log.Write(logTag, "порт " + id + ": тип=" + port.Kind
				+ " знач=" + port.ValueKind
				+ " пишется=" + (port.CanWrite ? "да" : "нет")
				+ " значение=" + value.ToString("F2"));
		}

		private void PollPorts()
		{
			List<string> dirty = null;
			foreach (KeyValuePair<string, FastPort> pair in trackedPorts)
			{
				if (pair.Value == null)
				{
					continue;
				}
				float value = pair.Value.Get();
				float last;
				if (!lastPortValues.TryGetValue(pair.Key, out last))
				{
					last = float.NaN;
				}
				// Порог крупный: автоматика пишет непрерывную openness и
				// меняет порт почти каждый кадр — с мелким порогом журнал
				// «переключение» превратился бы в сотни строк в минуту.
				// Ручные щелчки (0/1) по-прежнему видны.
				if (Mathf.Abs(value - last) > 0.1f)
				{
					if (dirty == null)
					{
						dirty = new List<string>();
					}
					dirty.Add(pair.Key);
					lastPortValues[pair.Key] = value;
				}
			}
			if (dirty == null)
			{
				return;
			}
			StringBuilder sb = new StringBuilder();
			for (int i = 0; i < dirty.Count; i++)
			{
				string id = dirty[i];
				if (i > 0)
				{
					sb.Append("; ");
				}
				sb.Append(id).Append(": ")
					.Append(lastPortValues[id].ToString("F2"));
			}
			TE3Log.Write(logTag, "переключение: " + sb);
		}

		// ------------------------------------------------------------------
		// Меши жалюзи
		// ------------------------------------------------------------------

		private void BuildExpectedMeshes()
		{
			for (int i = 1; i <= 31; i++)
			{
				expectedMeshes.Add("za" + i);
			}
			for (int i = 1; i <= 13; i++)
			{
				expectedMeshes.Add("zz" + i);
			}
			for (int i = 1; i <= 13; i++)
			{
				expectedMeshes.Add("z" + i);
			}
		}

		private void ScanMeshes()
		{
			meshAttempts++;
			Transform[] all = car.GetComponentsInChildren<Transform>(true);
			int foundNow = 0;
			int candidates = 0;
			StringBuilder missing = new StringBuilder();
			foreach (Transform t in all)
			{
				if (t == null || t == transform)
				{
					continue;
				}
				string name = t.name;
				if (expectedMeshes.Contains(name))
				{
					if (loggedMeshes.Add(name))
					{
						LogMesh(name, t);
					}
					foundNow++;
					continue;
				}
				// Кандидаты вне шаблона (za_1, ZA7, louver12...): имя
				// начинается на z и содержит цифру — в вагоне больше
				// подобного не встречается, но ограничим выхлоп всё же.
				if (name.Length >= 2 && (name[0] == 'z' || name[0] == 'Z')
					&& candidates < 30 && HasDigit(name)
					&& !loggedCandidates.Contains(name))
				{
					candidates++;
					loggedCandidates.Add(name);
					TE3Log.Write(logTag, "кандидат (не по шаблону) "
						+ name + ": " + Describe(t));
				}
			}
			int have = loggedMeshes.Count;
			if (have >= MaxMeshes)
			{
				meshesDone = true;
				TE3Log.Write(logTag, "мешей найдено " + have + "/"
					+ MaxMeshes + " (попытка " + meshAttempts
					+ ") — разведка мешей завершена");
				return;
			}
			bool summarize = meshAttempts == 1 || meshAttempts % 12 == 0
				|| meshAttempts >= MaxAttempts;
			if (summarize)
			{
				foreach (string expected in expectedMeshes)
				{
					if (!loggedMeshes.Contains(expected))
					{
						if (missing.Length > 0)
						{
							missing.Append(' ');
						}
						missing.Append(expected);
					}
				}
				TE3Log.Write(logTag, "попытка " + meshAttempts + ": мешей "
					+ have + "/" + MaxMeshes + " в этой попытке найдено "
					+ foundNow + ", нет: " + missing);
			}
			if (meshAttempts >= MaxAttempts)
			{
				// Список не найденных уже напечатан в summarize выше —
				// здесь только финальная отметка о прекращении.
				meshesDone = true;
				TE3Log.Write(logTag, "мешей найдено " + have + "/" + MaxMeshes
					+ " — попытки прекращены");
			}
		}

		private static bool HasDigit(string name)
		{
			for (int i = 0; i < name.Length; i++)
			{
				if (name[i] >= '0' && name[i] <= '9')
				{
					return true;
				}
			}
			return false;
		}

		private void LogMesh(string name, Transform t)
		{
			Renderer rend = t.GetComponent<Renderer>();
			string rendererInfo;
			if (rend == null)
			{
				rendererInfo = "renderer=НЕТ";
			}
			else
			{
				Bounds b = rend.bounds;
				Vector3 localCenter = t.InverseTransformPoint(b.center);
				rendererInfo = "renderer=" + rend.GetType().Name
					+ " mesh=" + MeshInfo(rend)
					+ " активен=" + (t.gameObject.activeSelf ? "да" : "нет")
					+ "/" + (t.gameObject.activeInHierarchy ? "иер" : "нет-иер")
					+ " | центр границ в локальных=(" + F3(localCenter) + ")"
					+ " границы мира: ц=(" + F3(b.center) + ")"
					+ " р=(" + F3(b.size) + ")";
			}
			TE3Log.Write(logTag, "меш " + name + ": " + Describe(t)
				+ " | " + rendererInfo);
		}

		private static string MeshInfo(Renderer rend)
		{
			MeshRenderer meshRenderer = rend as MeshRenderer;
			if (meshRenderer != null)
			{
				MeshFilter filter = meshRenderer.GetComponent<MeshFilter>();
				if (filter != null && filter.sharedMesh != null)
				{
					return filter.sharedMesh.name + "("
						+ filter.sharedMesh.vertexCount + "v)";
				}
				return "<без меша>";
			}
			if (rend is SkinnedMeshRenderer)
			{
				SkinnedMeshRenderer skinned = (SkinnedMeshRenderer)rend;
				if (skinned.sharedMesh != null)
				{
					return skinned.sharedMesh.name + "("
						+ skinned.sharedMesh.vertexCount + "v, skin)";
				}
				return "<skin без меша>";
			}
			return "<не меш>";
		}

		// Полный путь от вагона + локальная геометрия transform'а. Смещение
		// центра границ в локальных координатах — главная цифра: она
		// показывает, лежит ли точка поворота внутри створки или в стороне
		// (в последнем случае вращение вокруг transform уведёт меш).
		private string Describe(Transform t)
		{
			Transform parent = t.parent;
			string parentInfo = parent == null
				? "родитель=нет"
				: "родитель=" + parent.name
					+ " locEuler=" + F3(parent.localEulerAngles);
			return "путь=" + Path(t) + " | " + parentInfo
				+ " | locPos=" + F3(t.localPosition)
				+ " locEuler=" + F3(t.localEulerAngles)
				+ " locRot=(" + F4(t.localRotation) + ")"
				+ " scale=" + F3(t.lossyScale);
		}

		private string Path(Transform t)
		{
			StringBuilder sb = new StringBuilder(t.name);
			Transform current = t.parent;
			for (int depth = 0; current != null && current != car.transform
				&& depth < 8; depth++)
			{
				sb.Insert(0, '/').Insert(0, current.name);
				current = current.parent;
			}
			return sb.ToString();
		}

		private static string F3(Vector3 v)
		{
			return "(" + v.x.ToString("F3") + "; " + v.y.ToString("F3")
				+ "; " + v.z.ToString("F3") + ")";
		}

		private static string F4(Quaternion q)
		{
			return q.x.ToString("F4") + "; " + q.y.ToString("F4") + "; "
				+ q.z.ToString("F4") + "; " + q.w.ToString("F4");
		}
	}
}
