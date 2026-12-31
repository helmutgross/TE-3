using System;

namespace TE3Logic
{
	// Общий helpers для определения направления движения секции.
	//
	// Используется и ALSN-системой (AlsnSystem), и провайдером сигналов
	// (AlsnSignalsProvider). Ранее дублировался в обоих классах — теперь
	// живёт в одном месте.
	//
	// Направление подтверждается реверсором секции и самим движением:
	// на остановке смотрим в сторону, куда выставлен реверс, а не угадываем
	// по знаку скорости.
	public class AlsnDirectionHelper
	{
		private const double StopSpeed = 0.035;
		private const double StartSpeed = 0.15;
		private const double ConfirmationSeconds = 0.15;

		private bool initialized;
		private bool stopped;
		private int active = 1;
		private int candidate;
		private double since = double.NaN;
		private double lastTime = double.NaN;

		public int Active => active;

		public int Observe(double speed, double reverser, double time)
		{
			int intent = 0;
			if (!double.IsNaN(reverser) && !double.IsInfinity(reverser))
			{
				intent = reverser > 0.6 ? 1 : (reverser < 0.4 ? -1 : 0);
			}
			if (double.IsNaN(speed) || double.IsInfinity(speed)
				|| double.IsNaN(time) || double.IsInfinity(time))
			{
				stopped = false;
				since = double.NaN;
				return active;
			}
			if (!initialized)
			{
				active = intent != 0 ? intent : active;
				initialized = true;
			}
			if (!double.IsNaN(lastTime) && (time < lastTime || time - lastTime > 1.0))
			{
				stopped = false;
				since = double.NaN;
			}
			lastTime = time;
			if (intent != candidate)
			{
				candidate = intent;
				since = double.NaN;
			}
			if (Math.Abs(speed) <= StopSpeed)
			{
				stopped = true;
			}
			else if (speed * active >= StartSpeed)
			{
				stopped = false;
				since = double.NaN;
			}
			if (intent == 0 || intent == active)
			{
				since = double.NaN;
				if (Math.Abs(speed) >= StartSpeed)
				{
					stopped = false;
				}
				return active;
			}
			if (!stopped || speed * intent < StartSpeed)
			{
				since = double.NaN;
				return active;
			}
			if (double.IsNaN(since))
			{
				since = time;
			}
			if (time - since >= ConfirmationSeconds)
			{
				active = intent;
				stopped = false;
				since = double.NaN;
			}
			return active;
		}

		public void Reset()
		{
			initialized = false;
			stopped = false;
			active = 1;
			candidate = 0;
			since = double.NaN;
			lastTime = double.NaN;
		}
	}
}
