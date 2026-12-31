using UnityEngine;

namespace TE3Logic
{
	// Привод холодильника отдельной секции. Порты тумблеров хранят
	// ручные положения в обоих режимах. Автоматика управляет приводом.
	internal sealed class Te3CoolingAuto
	{
		internal const byte Upper = 1;
		internal const byte Left = 2;
		internal const byte Right = 4;
		internal const byte Fan = 8;
		internal const byte ThermalCutout = 16;
		internal const float TravelTime = 6f;

		// Рабочие уставки автоматики для модели 2Д100 с гистерезисом.
		private const float LouverWaterOn = 76f;
		private const float LouverWaterOff = 71f;
		private const float LouverOilOn = 64f;
		private const float LouverOilOff = 59f;
		private const float FanWaterOn = 82f;
		private const float FanWaterOff = 76f;
		private const float FanOilOn = 69f;
		private const float FanOilOff = 64f;

		private bool autoLouvers;
		private bool autoFan;
		private float upper;
		private float left;
		private float right;
		private float fanSpeed;

		public byte State { get; private set; }
		public float AirOpening => Mathf.Min(upper, (left + right) * 0.5f);
		public float FanSpeed => fanSpeed;

		public void Update(float dt, bool automatic, byte manual, bool engineRunning, float water, float oil)
		{
			if (automatic)
			{
				autoLouvers = Thermostat(autoLouvers, water, oil,
					LouverWaterOn, LouverWaterOff, LouverOilOn, LouverOilOff);
				autoFan = Thermostat(autoFan, water, oil, FanWaterOn, FanWaterOff, FanOilOn, FanOilOff);
			}
			else
			{
				autoLouvers = false;
				autoFan = false;
			}

			byte request = automatic
				? (byte)((autoLouvers || autoFan ? Upper | Left | Right : 0) | (autoFan ? Fan : 0))
				: manual;
			State = (byte)(request & (Upper | Left | Right));
			float step = dt / TravelTime;
			upper = Mathf.MoveTowards(upper, (State & Upper) != 0 ? 1f : 0f, step);
			left = Mathf.MoveTowards(left, (State & Left) != 0 ? 1f : 0f, step);
			right = Mathf.MoveTowards(right, (State & Right) != 0 ? 1f : 0f, step);
			if (engineRunning && (request & Fan) != 0 && AirOpening > 0.1f)
				State |= Fan;
			fanSpeed = Mathf.MoveTowards(fanSpeed, (State & Fan) != 0 ? 1f : 0f, dt / 2f);
		}

		private static bool Thermostat(bool wasOn, float water, float oil,
			float waterOn, float waterOff, float oilOn, float oilOff)
		{
			return wasOn ? water > waterOff || oil > oilOff : water >= waterOn || oil >= oilOn;
		}
	}
}
