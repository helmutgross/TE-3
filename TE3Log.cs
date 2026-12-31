using System;
using System.IO;
using System.Text;
using UnityEngine;
using UnityModManagerNet;

namespace TE3Logic
{
	// Логирование в файл рядом с модом (TE3_debug.log), чтобы можно было
	// прислать лог после теста. Дублирует всё в лог UnityModManager.
	// Запись буферизуется и сбрасывается пачкой, чтобы не тормозить в кадре.
	public static class TE3Log
	{
		private const int FlushThreshold = 24;

		private static readonly object gate = new object();
		private static readonly StringBuilder buffer = new StringBuilder(1024);

		private static string filePath;
		private static UnityModManager.ModEntry mod;
		private static bool verbose;
		private static int pending;
		private static float lastFlushTime;
		private static int writeErrors;

		public static string FilePath { get { return filePath; } }
		public static bool Verbose { get { return verbose; } set { verbose = value; } }

		public static void Init(string modPath, UnityModManager.ModEntry modEntry, bool verboseLogging)
		{
			mod = modEntry;
			verbose = verboseLogging;
			pending = 0;
			writeErrors = 0;
			lastFlushTime = 0f;
			buffer.Length = 0;
			try
			{
				if (!string.IsNullOrEmpty(modPath))
				{
					filePath = Path.Combine(modPath, "TE3_debug.log");
					if (File.Exists(filePath))
					{
						string previousPath = Path.Combine(modPath, "TE3_debug.previous.log");
						File.Copy(filePath, previousPath, overwrite: true);
					}
					File.WriteAllText(filePath, "=== TE3Logic " + typeof(TE3Log).Assembly.GetName().Version
						+ " " + DateTimeOffset.Now.ToString("O") + " ===" + Environment.NewLine, Encoding.UTF8);
				}
			}
			catch (Exception ex)
			{
				filePath = null;
				Debug.LogWarning("[TE3] Не удалось открыть файл лога: " + ex.Message);
			}
			Write("INIT", "файл лога: " + (filePath ?? "<недоступен>") + ", подробный=" + verbose);
		}

		public static void Write(string tag, string message)
		{
			string line = string.Concat(
				DateTime.Now.ToString("HH:mm:ss.fff"), " [f", Time.frameCount.ToString(), "] ",
				"[", tag, "] ", message, Environment.NewLine);

			if (mod != null)
			{
				mod.Logger.Log("[TE3] [" + tag + "] " + message);
			}
			else
			{
				Debug.Log("[TE3] [" + tag + "] " + message);
			}

			AppendLine(line);
		}

		// Только в файл, без игровой консоли. Подробные сообщения идут
		// раз в кадр, а UnityModManager показывает каждое в своём окне и
		// пишет в Player.log: 2000 строк [CAL] за сессию заслоняют собой
		// всё остальное, включая настоящие ошибки. В файле они остаются.
		public static void WriteFile(string tag, string message)
		{
			string line = string.Concat(
				DateTime.Now.ToString("HH:mm:ss.fff"), " [f", Time.frameCount.ToString(), "] ",
				"[", tag, "] ", message, Environment.NewLine);

			AppendLine(line);
		}

		private static void AppendLine(string line)
		{
			lock (gate)
			{
				buffer.Append(line);
				pending++;
				bool timeToFlush = Time.realtimeSinceStartup - lastFlushTime >= 1f;
				if (pending >= FlushThreshold || timeToFlush)
				{
					FlushInternal();
				}
			}
		}

		// Подробные сообщения (раз в кадр/часто) — только при verbose.
		public static void V(string tag, string message)
		{
			if (verbose)
			{
				WriteFile(tag, message);
			}
		}

		public static void Flush()
		{
			lock (gate)
			{
				FlushInternal();
			}
		}

		private static void FlushInternal()
		{
			if (pending == 0 || buffer.Length == 0)
			{
				return;
			}
			pending = 0;
			lastFlushTime = Time.realtimeSinceStartup;
			if (filePath == null)
			{
				return;
			}
			try
			{
				File.AppendAllText(filePath, buffer.ToString(), Encoding.UTF8);
				writeErrors = 0;
			}
			catch (Exception ex)
			{
				// Не глушим лог навсегда после первой ошибки
				// (занятый файл, полный диск): буфер терялся
				// и диагностика пропадала. Пытаемся
				// повторно несколько раз, потом сдаёмся.
				writeErrors++;
				if (writeErrors >= 3)
				{
					filePath = null;
				}
				Debug.LogWarning("[TE3] Запись лога прервана (" + writeErrors + "): " + ex.Message);
			}
			buffer.Length = 0;
		}
	}
}
