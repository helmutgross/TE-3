using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TE3Logic
{
	// Подсветка приборов. Меш LAMPS/OsvPrib/Emis/prib-shkaly по умолчанию
	// светится белым. Задача — только перекрасить эмиссию в тёплый жёлтый
	// и не мешать включению: состояние берём из порта dashLight.EXT_IN,
	// которым управляет штатная кнопка подсветки.
	//
	// Лампы АЛСН сюда не относятся: у них своя логика в AlsnSystem.
	public class InstrumentBacklight : MonoBehaviour
	{
		// Ищем по началу имени: среда и сам мод дописывают к материалам
		// хвост " (Instance)", и точное сравнение перестаёт находить шкалу.
		private static readonly string[] Targets = { "prib-shkaly" };

		// Стандартный порт подсветки приборов.
		private const string BacklightPortId = "dashLight.EXT_IN";

		// Рядом с шкалами лежит Point Light из LAMPS/OsvPrib: он даёт
		// отсвет на панель. Красим в тот же тон, иначе жёлтые шкалы
		// стоят в белом свете и выглядят выбитыми из кабины.
		private const string LampGroupName = "OsvPrib";

		// Порты опрашиваем часто: задержка на включение подсветки видна
		// глазом. Перекраску материала делаем только при смене состояния
		// и раз в Refresh для страховки от аниматора приборов.
		private const float PollIntervalS = 0.05f;
		private const float RefreshIntervalS = 0.5f;

		// Тёплый жёлтый советской подсветки: уходит в оранжевый, иначе
		// шкалы не отличить от обычной белёщей подсветки.
		private static readonly Color BacklightColor = new Color(1.00f, 0.68f, 0.28f);
		// Чуть выше единицы, чтобы шкалы попадали в bloom. Поднимать сильнее
		// не стоит: панель большая, и засветка пойдёт по всей кабине.
		private const float BacklightBoost = 1.15f;

		private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
		private static readonly int BaseColorId = Shader.PropertyToID("_Color");

		// Слот материала на рендерере: красим и материал, и MPB.
		private struct Slot
		{
			public Renderer Renderer;
			public int Index;
		}

		// Материалы и лампы запоминаем один раз: обращение к renderer
		// .materials создаёт новый инстанс материала, а перекраска идёт
		// постоянно и плодила бы их без конца.
		private readonly List<Slot> slots = new List<Slot>();
		private readonly List<Material> materials = new List<Material>();
		private readonly List<Light> lights = new List<Light>();
		private readonly List<string> paths = new List<string>();
		private readonly Dictionary<string, FastPort> fPorts =
			new Dictionary<string, FastPort>(StringComparer.OrdinalIgnoreCase);
		private MaterialPropertyBlock block;

		private TrainCar car;
		private bool interiorEventHooked;
		private bool discovered;
		private bool backlightOn;
		private bool portLogged;
		private float pollTimer;
		private float refreshTimer;
		private string lastReport = "";

		private void Start()
		{
			car = GetComponent<TrainCar>();
			block = new MaterialPropertyBlock();
			// Шкалы живут внутри кабины, а она появляется позже сима,
			// поэтому ждём её загрузки.
			if (car != null && !interiorEventHooked)
			{
				car.InteriorLoaded += OnInteriorLoaded;
				interiorEventHooked = true;
			}
			StartCoroutine(InitPorts());
		}

		private void OnDestroy()
		{
			if (car != null && interiorEventHooked)
			{
				car.InteriorLoaded -= OnInteriorLoaded;
				interiorEventHooked = false;
			}
			slots.Clear();
			materials.Clear();
			lights.Clear();
			paths.Clear();
			fPorts.Clear();
			// НЕ трогаем SimPortReader.Forget(car): компонент держит
			// собственный разбор fPorts и общим кэшем не пользуется.
			// Сброс заставлял все подсистемы секции перестраивать
			// карту портов.
			discovered = false;
		}

		private void OnInteriorLoaded(GameObject interior)
		{
			// После перезагрузки кабины все инстансы материалов и ламп
			// из старой кабины уже мертвы — ищем заново.
			slots.Clear();
			materials.Clear();
			lights.Clear();
			paths.Clear();
			discovered = false;
			lastReport = "";
		}

		// Разбор портов sim. Дублирует AlsnSystem: там свой жизненный цикл,
		// и выносить общее сейчас рискованнее, чем повторить двадцать строк.
		private IEnumerator InitPorts()
		{
			int retries = 0;
			while (retries < 20)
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
					PropertyInfo flowProp = child.GetType().GetProperty("SimulationFlow",
						BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (flowProp == null)
					{
						continue;
					}
					object flow = null;
					try
					{
						flow = flowProp.GetValue(child, null);
					}
					catch (Exception ex)
					{
						TE3Log.Write("PRIB", "ОШИБКА чтения SimulationFlow: " + ex.Message);
						yield break;
					}
					if (flow == null)
					{
						break;
					}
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
								PropertyInfo valueProp = entry.Value.GetType().GetProperty("Value");
								if (valueProp == null)
								{
									continue;
								}
								fPorts[entry.Key.ToString()] = new FastPort(entry.Value, valueProp);
							}
						}
					}
					catch (Exception ex)
					{
						TE3Log.Write("PRIB", "ОШИБКА разбора портов: " + ex.Message);
						yield break;
					}
				if (!portLogged)
				{
					portLogged = true;
					TE3Log.Write("PRIB", "секция=" + Te3Sections.Name(car)
						+ " портов в sim=" + fPorts.Count
						+ ", " + BacklightPortId + "="
						+ (fPorts.ContainsKey(BacklightPortId) ? "есть" : "НЕТ")
						+ ", " + Te3Sections.Describe(car));
				}
					yield break;
				}
			}
			if (!portLogged)
			{
				portLogged = true;
				TE3Log.Write("PRIB", "sim не найден, порт " + BacklightPortId + " читать нечем");
			}
		}

		private void Update()
		{
			// Фильтр по PlayerManager.Car убран намеренно. На двухсекционном
			// ТЭ-3 шкалы должны гореть в обеих кабинах: это два независимых
			// вагона со своими интерьерами, и второй ничем не управляется из
			// первого. Раньше незанятая секция не красилась никогда, и её
			// эмиссия оставалась штатной белой.
			if (car == null)
			{
				return;
			}
			pollTimer += Time.deltaTime;
			refreshTimer += Time.deltaTime;
			if (pollTimer < PollIntervalS)
			{
				return;
			}
			pollTimer = 0f;

			bool on = ReadPort();
			if (on != backlightOn || refreshTimer >= RefreshIntervalS)
			{
				refreshTimer = 0f;
				backlightOn = on;
				Apply();
			}
		}

		private bool ReadPort()
		{
			// Пока порт не найден, эмиссию не включаем: лучше тёмная
			// шкала, чем постоянно горящая.
			if (fPorts.Count == 0 || !fPorts.TryGetValue(BacklightPortId, out FastPort port))
			{
				return false;
			}
			return port.Get() > 0.001f;
		}

		private void Apply()
		{
			GameObject interior = car != null ? car.loadedInterior : null;
			if (interior == null)
			{
				return;
			}
			if (!discovered)
			{
				Discover(interior);
			}
			// Выключенная подсветка — это чёрная эмиссия, а не отсутствие
			// материала: ключ _EMISSION держим включённым, чтобы наше
			// значение побеждало штатную белую эмиссию шкалы.
			Color emission = backlightOn
				? new Color(BacklightColor.r * BacklightBoost,
					BacklightColor.g * BacklightBoost,
					BacklightColor.b * BacklightBoost, 1f)
				: new Color(0f, 0f, 0f, 1f);

			int viaColor = 0;
			foreach (Material mat in materials)
			{
				if (mat == null)
				{
					continue;
				}
				if (mat.HasProperty(EmissionColorId))
				{
					mat.SetColor(EmissionColorId, emission);
					// У неэмиссивного материала ключ выключен, и без
					// него цвет просто не попадёт в шейдер.
					mat.EnableKeyword("_EMISSION");
				}
				else if (mat.HasProperty(BaseColorId))
				{
					// Unlit-шейдер читает цвет из _Color.
					mat.SetColor(BaseColorId, emission);
					viaColor++;
				}
			}

			// Через MaterialPropertyBlock обязательно: аниматор приборов
			// перезаписывает свойство материала каждый кадр, и запись в
			// сам материал проигрывает с ним. MPB сильнее материала.
			int viaBlock = 0;
			foreach (Slot slot in slots)
			{
				if (slot.Renderer == null)
				{
					continue;
				}
				// Сначала читаем текущий блок, чтобы не затереть чужие
				// переопределения этого же рендерера.
				slot.Renderer.GetPropertyBlock(block, slot.Index);
				block.SetColor(EmissionColorId, emission);
				slot.Renderer.SetPropertyBlock(block, slot.Index);
				viaBlock++;
			}

			foreach (Light light in lights)
			{
				if (light != null)
				{
					// Только цвет: яркость отсвета настраивается отдельно
					// лампами АЛСН, и менять её здесь нельзя.
					light.color = BacklightColor;
				}
			}

			string report = "подсветка=" + (backlightOn ? "вкл" : "выкл")
				+ " секция=" + Te3Sections.Name(car)
				+ " порт=" + BacklightPortId + "=" + (backlightOn ? "1" : "0")
				+ " поверхностей=" + slots.Count
				+ " mpб=" + viaBlock
				+ " через_Color=" + viaColor
				+ " emission=" + emission.ToString("F2")
				+ " шейдер=" + Describe()
				+ " объекты=" + (paths.Count > 0 ? string.Join(",", paths.ToArray()) : "НЕ НАЙДЕНО");
			if (!string.Equals(report, lastReport, StringComparison.Ordinal))
			{
				lastReport = report;
				TE3Log.Write("PRIB", report);
			}
		}

		// Ищем шкалы один раз и держим ссылки на их материалы и лампы.
		private void Discover(GameObject interior)
		{
			discovered = true;
			Transform root = interior.transform;
			Renderer[] renderers = interior.GetComponentsInChildren<Renderer>(true);
			foreach (Renderer rend in renderers)
			{
				if (rend == null)
				{
					continue;
				}
				string byObject = MatchName(rend.gameObject.name);
				Material[] shared = rend.sharedMaterials;
				for (int i = 0; i < shared.Length; i++)
				{
					if (shared[i] == null)
					{
						continue;
					}
					// Объект с таким именем подходит целиком, иначе проверяем имя
					// материала — он может называться иначе.
					if (byObject.Length == 0 && !Matches(shared[i].name))
					{
						continue;
					}
					// renderer.materials, а не sharedMaterials: инстанс умирает
					// вместе с кабиной, а правка ассета осталась бы в памяти
					// после выгрузки мода.
					Material mat = rend.materials[i];
					slots.Add(new Slot { Renderer = rend, Index = i });
					if (!materials.Contains(mat))
					{
						materials.Add(mat);
					}
					string entry = RelativePath(rend.transform, root) + "[" + shared[i].name + "]";
					if (!paths.Contains(entry))
					{
						paths.Add(entry);
					}
				}
			}
			Light[] allLights = interior.GetComponentsInChildren<Light>(true);
			foreach (Light light in allLights)
			{
				if (light != null && InLampGroup(light.transform, LampGroupName) && !lights.Contains(light))
				{
					lights.Add(light);
				}
			}
		}

		private static string MatchName(string name)
		{
			return Matches(name) ? name : string.Empty;
		}

		private static bool Matches(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return false;
			}
			foreach (string target in Targets)
			{
				if (name.StartsWith(target, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
			return false;
		}

		private string Describe()
		{
			if (materials.Count == 0)
			{
				return "НЕ НАЙДЕНО";
			}
			string sb = string.Empty;
			foreach (Material mat in materials)
			{
				string pair = mat.shader.name + "|" + mat.name;
				if (sb.IndexOf(pair, StringComparison.Ordinal) < 0)
				{
					sb += (sb.Length > 0 ? " " : string.Empty) + pair;
				}
			}
			return sb;
		}

		private static string RelativePath(Transform t, Transform root)
		{
			string sb = string.Empty;
			Transform cur = t;
			int guard = 0;
			while (cur != null && guard < 16)
			{
				if (sb.Length > 0)
				{
					sb = "/" + sb;
				}
				sb = cur.name + sb;
				if (cur == root)
				{
					break;
				}
				cur = cur.parent;
				guard++;
			}
			return sb;
		}

		private static bool InLampGroup(Transform t, string groupName)
		{
			int guard = 0;
			while (t != null && guard < 16)
			{
				if (string.Equals(t.name, groupName, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
				t = t.parent;
				guard++;
			}
			return false;
		}
	}
}