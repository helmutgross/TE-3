using System;
using System.Reflection;
using UnityEngine;
using UnityModManagerNet;
using Object = UnityEngine.Object;

namespace TE3Logic
{
	// Подключает провайдер сигналов прямо в основную сборку. Внешних
	// dll и жёстких ссылок на мод сигналов нет: провайдер ищет
	// Signals.Game рефлексией и грузится сам. Если мода сигналов нет
	// или мир ещё не готов — АЛСН работает по знакам (SignBased),
	// как во времена старого мода М62.
	public static class AlsnBridge
	{
		private const string SignalsAssemblyName = "Signals.Game";

		private static Assembly signalsAssembly;
		private static AlsnSignalsProvider provider;
		private static GameObject retryHost;
		private static bool subscribed;
		private static bool worldHooked;

	// Имя намеренно НЕ Load: UMM сканирует сборку в поисках входа
	// Load(ModEntry) и зовёт первое совпадение — лишний void Load уводил
	// запуск мимо Main.Load (мод Active, но код не исполнялся).
	public static void Connect(UnityModManager.ModEntry modEntry)
		{
			try
			{
				Subscribe();
				EnsureRetryHost();
				HookWorldStreaming();
				TryRegister();
			}
			catch (Exception ex)
			{
				TE3Log.Write("ALSN", "ошибка загрузки: " + ex.Message);
			}
		}

		private static void Subscribe()
		{
			if (subscribed)
			{
				return;
			}
			UnityModManager.toggleModsListen += new UnityModManager.ToggleModsListen(OnModToggled);
			subscribed = true;
		}

		private static void HookWorldStreaming()
		{
			if (worldHooked)
			{
				return;
			}
			WorldStreamingInit.LoadingStatusChanged += OnWorldLoadingChanged;
			worldHooked = true;
		}

		private static void EnsureRetryHost()
		{
			if (retryHost != null)
			{
				return;
			}
			retryHost = new GameObject("TE3AlsnRetryHost");
			Object.DontDestroyOnLoad(retryHost);
			retryHost.AddComponent<AlsnRetryRunner>();
		}

		private static void OnModToggled(UnityModManager.ModEntry entry, bool newState)
		{
			TryRegister();
		}

		private static void OnWorldLoadingChanged(string message, bool isError, float percent)
		{
			TryRegister();
		}

		// Создаёт провайдер, когда Signals.Game загружен и мир сигналов
		// готов. Иначе провайдер не ставим — АЛСН идёт по знакам.
		public static bool TryRegister()
		{
			if (provider != null && AlsnLampRegistry.Provider == provider)
			{
				return true;
			}
			try
			{
				if (!IsDvSignalsReady())
				{
					AlsnLampRegistry.Provider = null;
					return false;
				}
				if (provider == null)
				{
					provider = new AlsnSignalsProvider(signalsAssembly);
				}
				AlsnLampRegistry.Provider = provider;
				TE3Log.Write("ALSN", "провайдер сигналов DVSignals активен (рефлексия)");
				// Разовый снимок сигнального мира в лог: словарь Id
				// аспектов задаёт пак, и это единственный способ его увидеть.
				provider.LogInventory();
				return true;
			}
			catch (Exception ex)
			{
				AlsnLampRegistry.Provider = null;
				provider = null;
				TE3Log.Write("ALSN", "провайдер сигналов недоступен: " + ex.Message);
				return false;
			}
		}

		private static bool IsDvSignalsReady()
		{
			if (signalsAssembly == null)
			{
				signalsAssembly = FindSignalsAssembly();
			}
			if (signalsAssembly == null)
			{
				return false;
			}
			try
			{
				Type managerType = signalsAssembly.GetType("Signals.Game.SignalManager");
				if (managerType == null)
				{
					return false;
				}
				PropertyInfo running = managerType.GetProperty("Running",
					BindingFlags.Public | BindingFlags.Static);
				return running != null && running.GetValue(null, null) is bool b && b;
			}
			catch (Exception)
			{
				return false;
			}
		}

		private static Assembly FindSignalsAssembly()
		{
			Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
			for (int i = 0; i < loaded.Length; i++)
			{
				if (loaded[i] != null && loaded[i].GetName().Name == SignalsAssemblyName)
				{
					return loaded[i];
				}
			}
			return null;
		}

		// Периодический запрос сводки: при загрузке мира
		// аспекты назначаются не сразу, и первый замер
		// поймёт пустышку. Сам провайдер
		// держит троттлинг 5 с и один раз
		// пока не получит аспекты.
		public static void TryRefreshInventory()
		{
			if (provider != null)
			{
				provider.LogInventory();
			}
		}

		public static void Unload()
		{
			try
			{
				if (subscribed)
				{
					UnityModManager.toggleModsListen -= new UnityModManager.ToggleModsListen(OnModToggled);
					subscribed = false;
				}
				if (worldHooked)
				{
					WorldStreamingInit.LoadingStatusChanged -= OnWorldLoadingChanged;
					worldHooked = false;
				}
			}
			catch (Exception)
			{
				// отписка не критична
			}
			AlsnLampRegistry.Clear();
			provider = null;
			signalsAssembly = null;
			if (retryHost != null)
			{
				Object.Destroy(retryHost);
				retryHost = null;
			}
		}
	}

	// Повторяет попытку зарегистрировать провайдер, пока мод сигналов и
	// мир не появятся: они грузятся в разном порядке.
	public class AlsnRetryRunner : MonoBehaviour
	{
		private float sinceAttempt;
		private float total;
		private const float IntervalS = 2f;
		private const float GiveUpAfterS = 120f;
		// Индекс знаков копится до конца сессии, если активен DVSignals
		// (знаковый путь не вызывает PurgeStale). Чистим фоном.
		private float purgeTimer;

		private void Update()
		{
			total += Time.deltaTime;
			sinceAttempt += Time.deltaTime;
			if (sinceAttempt < IntervalS)
			{
				return;
			}
			sinceAttempt = 0f;
			purgeTimer += IntervalS;
			if (purgeTimer >= 30f)
			{
				purgeTimer = 0f;
				TrackIndexer.PurgeStale();
			}
			if (AlsnLampRegistry.Provider != null || total > GiveUpAfterS)
			{
				return;
			}
			AlsnBridge.TryRegister();
		}
	}
}
