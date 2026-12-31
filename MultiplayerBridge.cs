using System;
using System.Reflection;
using UnityEngine;
using UnityModManagerNet;
using Object = UnityEngine.Object;

namespace TE3Logic
{
	// Подключает отдельную сборку TE3Logic.Multiplayer.dll, которая
	// синхронизирует ТЭ-3 через мод Multiplayer.
	//
	// Схема как в АЛСН: основная сборка про мультиплеер не знает ничего и
	// работает с ним только через Te3Net. Вспомогательная dll подгружается
	// рефлексией — если её нет или мод Multiplayer не установлен, сетевого
	// слоя нет, и мод грузится штатно (одиночная игра).
	public static class MultiplayerBridge
	{
		private const string MpAssemblyName = "TE3Logic.Multiplayer";
		private const string MpBootstrapTypeName = "TE3Logic.Multiplayer.MultiplayerBootstrap";
		private const string MpBootstrapMethodName = "Load";

		private static Assembly mpAssembly;
		private static GameObject retryHost;

	// Имя намеренно НЕ Load: UMM сканирует сборку в поисках входа
	// Load(ModEntry) и зовёт первое совпадение — лишний void Load уводил
	// запуск мимо Main.Load (мод Active, но код не исполнялся).
	public static void Connect(UnityModManager.ModEntry modEntry)
		{
			try
			{
				if (!MultiplayerModPresent())
				{
					TE3Log.Write("MP", "мод Multiplayer не найден — ждём его загрузки");
					// Моды грузятся в произвольном порядке: если Multiplayer
					// появится позже, повторная попытка должна быть.
					EnsureRetryHost();
					return;
				}
				TryRegister(modEntry);
			}
			catch (Exception ex)
			{
				TE3Log.Write("MP", "ошибка загрузки: " + ex.Message);
			}
		}

		private static bool MultiplayerModPresent()
		{
			try
			{
				foreach (UnityModManager.ModEntry other in UnityModManager.modEntries)
				{
					if (other != null && other.Info != null && other.Info.Id == "Multiplayer")
					{
						return true;
					}
				}
			}
			catch (Exception)
			{
				// Список модов ещё не готов — считаем, что мультиплеера нет,
				// повторная попытка будет по таймеру.
			}
			return false;
		}

		private static void EnsureRetryHost()
		{
			if (retryHost != null)
			{
				return;
			}
			retryHost = new GameObject("TE3MultiplayerRetryHost");
			Object.DontDestroyOnLoad(retryHost);
			retryHost.AddComponent<MultiplayerRetryRunner>();
		}

		public static bool TryRegister(UnityModManager.ModEntry modEntry)
		{
			if (mpAssembly != null)
			{
				return true;
			}
			try
			{
				mpAssembly = FindMpAssembly();
				if (mpAssembly == null)
				{
					EnsureRetryHost();
					return false;
				}
				Type bootstrap = mpAssembly.GetType(MpBootstrapTypeName, false);
				if (bootstrap == null)
				{
					TE3Log.Write("MP", "в сборке нет типа " + MpBootstrapTypeName);
					mpAssembly = null;
					EnsureRetryHost();
					return false;
				}
				MethodInfo load = bootstrap.GetMethod(MpBootstrapMethodName,
					BindingFlags.Static | BindingFlags.Public);
				if (load == null)
				{
					TE3Log.Write("MP", "в загрузчике нет метода " + MpBootstrapMethodName);
					mpAssembly = null;
					EnsureRetryHost();
					return false;
				}
				object result = load.Invoke(null, new object[] { modEntry });
				// Load возвращает false, пока MPAPI.Instance ещё null (мод
				// Multiplayer не успел загрузиться). В этом случае сборку
				// нельзя считать зарегистрированной — иначе повторной
				// попытки не будет и сетевой слой не поднимется.
				if (load.ReturnType == typeof(bool)
					&& (!(result is bool) || !(bool)result))
				{
					TE3Log.Write("MP", "сетевой слой ещё не готов — повторим позже");
					mpAssembly = null;
					EnsureRetryHost();
					return false;
				}
				TE3Log.Write("MP", "сетевой слой зарегистрирован");
				return true;
			}
			catch (Exception ex)
			{
				Exception inner = ex is TargetInvocationException && ex.InnerException != null
					? ex.InnerException
					: ex;
				TE3Log.Write("MP", "регистрация не удалась: " + inner.Message);
				mpAssembly = null;
				EnsureRetryHost();
				return false;
			}
		}

		// Нужен таймеру повторных попыток: пока мод Multiplayer не загружен,
		// незачем каждые 2 секунды пытаться загрузить зависимую сборку.
		public static bool IsMultiplayerModPresent()
		{
			return MultiplayerModPresent();
		}

		private static Assembly FindMpAssembly()
		{
			foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
			{
				if (assembly.GetName().Name == MpAssemblyName)
				{
					return assembly;
				}
			}
			string baseDir = null;
			if (Main.mod != null && !string.IsNullOrEmpty(Main.mod.Path))
			{
				baseDir = System.IO.Path.GetDirectoryName(Main.mod.Path);
			}
			if (string.IsNullOrEmpty(baseDir))
			{
				return null;
			}
			string fullPath = System.IO.Path.Combine(baseDir, MpAssemblyName + ".dll");
			if (!System.IO.File.Exists(fullPath))
			{
				return null;
			}
			try
			{
				return Assembly.LoadFrom(fullPath);
			}
			catch (Exception ex)
			{
				TE3Log.Write("MP", "не удалось загрузить dll: " + ex.Message);
				return null;
			}
		}

		public static void Unload()
		{
			try
			{
				if (mpAssembly != null)
				{
					Type bootstrap = mpAssembly.GetType(MpBootstrapTypeName, false);
					if (bootstrap != null)
					{
						MethodInfo unload = bootstrap.GetMethod("Unload",
							BindingFlags.Static | BindingFlags.Public);
						if (unload != null)
						{
							unload.Invoke(null, null);
						}
					}
				}
			}
			catch (Exception ex)
			{
				TE3Log.Write("MP", "ошибка выгрузки: " + ex.Message);
			}
			Te3Net.Reset();
			mpAssembly = null;
			if (retryHost != null)
			{
				Object.Destroy(retryHost);
				retryHost = null;
			}
		}
	}

	// Пока мультиплеерный мод не поднялся, повторяем попытку подключить
	// сетевой слой: моды и мир грузятся в разном порядке.
	public class MultiplayerRetryRunner : MonoBehaviour
	{
		private float sinceAttempt;
		private float total;
		private const float IntervalS = 2f;
		private const float GiveUpAfterS = 120f;

		private void Update()
		{
			total += Time.deltaTime;
			sinceAttempt += Time.deltaTime;
			if (sinceAttempt < IntervalS)
			{
				return;
			}
			sinceAttempt = 0f;
			if (total > GiveUpAfterS || Te3Net.MultiplayerActive)
			{
				return;
			}
			// Пока мод Multiplayer не загружен, не пытаемся загрузить
			// зависимую от него сборку: это только засоряет лог.
			if (!MultiplayerBridge.IsMultiplayerModPresent())
			{
				return;
			}
			if (MultiplayerBridge.TryRegister(null))
			{
				Destroy(gameObject);
			}
		}
	}
}
