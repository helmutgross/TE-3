using System;
using UnityEngine;

namespace TE3Logic
{
	public enum EpkLogicMode
	{
		Simplified,
		Realistic
	}

	public struct EpkConfig
	{
		public int PeriodGreenYellow;
		public int PeriodWhite;
		public int ConfirmWindow;
		public int RbHoldMax;
		public bool AntiHoldEnabled;
		public bool DisableOnCoast;
		public bool SpeedSanctionEnabled;
		public int SpeedSanctionLimit;
		public bool ShuntingDefault;
	}

	public interface IEpkLogic
	{
		void Reset();

		void Tick(int lampCode, float speedKmh, bool rbPressed, bool rbEdge, bool epkEnabledEdge, float brakeCylinderPressure, float throttleVal, bool shuntingMode, EpkConfig cfg, float dt, Action<string, float> setVal);

		// Срыв активен (экстренное): оркестратор держит разрядку ТМ,
		// пока true, и закрывает её при переходе в false.
		bool Tripped { get; }
	}

	// Упрощённая логика ЭПК — один в один из старого мода М62.
	// Кран ЭПК (kranEPK) здесь не участвует: его срыв обрабатывает
	// оркестратор в AlsnSystem до вызова Tick.
	public class SimplifiedEpkLogic : IEpkLogic
	{
		private const float EmergencyDelaySec = 7f;
		private const float ShortWhistleSec = 1f;
		private const float PeriodicIntervalSec = 120f;
		private const float StandstillSpeedKmh = 5f;
		private const float StandstillBrakePressure = 1f;

		private int currentLamp = -1;
		private float epkTimer;
		private float periodicTimer;
		private float shortWhistleTimer;
		private bool isEpkBlowing;
		private bool isShortWhistle;
		private bool isEmergency;
		private float recoverHoldTimer;

		public bool Tripped { get { return isEmergency; } }

		public void Reset()
		{
			isEmergency = false;
			isEpkBlowing = false;
			isShortWhistle = false;
			epkTimer = 0f;
			periodicTimer = 0f;
			shortWhistleTimer = 0f;
			currentLamp = -1;
		}

		public void Tick(int lampCode, float speedKmh, bool rbPressed, bool rbPressedEdge, bool epkEnabledEdge, float brakeCylinderPressure, float throttleVal, bool shuntingMode, EpkConfig cfg, float dt, Action<string, float> setVal)
		{
			if (isEmergency)
			{
				// Авария должна сниматься, как в ПТЭ-логике:
				// пока поезд идёт и рукоятка в нейтрали, держим срыв. Раньше
				// выход был только через Reset() — поездка ломалась навсегда.
				setVal("EPK_control.EXT_IN", 1f);
				setVal("EPK_Zvuk.EXT_IN", 1f);
				setVal("TrainBrake.EXT_IN", 1f);
				setVal("throttle.EXT_IN", 0f);
				// Восстановление: поезд остановлен (тяга в нейтрали, давление в ТЦ
				// держится) + подтверждение РБ. Дальше считаем нормальный режим.
				bool stopped = Mathf.Abs(throttleVal) < 0.05f
					&& speedKmh < StandstillSpeedKmh
					&& brakeCylinderPressure >= StandstillBrakePressure;
				if (stopped && (rbPressedEdge || (rbPressed && recoverHoldTimer <= 0f)))
				{
					isEmergency = false;
					epkTimer = 0f;
					periodicTimer = 0f;
					isEpkBlowing = false;
					isShortWhistle = false;
					setVal("EPK_control.EXT_IN", 0f);
					setVal("EPK_Zvuk.EXT_IN", 0f);
					setVal("TrainBrake.EXT_IN", 0f);
					TE3Log.Write("EPK", "восстановление после аварийного срыва");
				}
				else if (rbPressed)
				{
					recoverHoldTimer += dt;
				}
				else
				{
					recoverHoldTimer = 0f;
				}
				return;
			}

			if (isShortWhistle)
			{
				setVal("EPK_control.EXT_IN", 1f);
				setVal("EPK_Zvuk.EXT_IN", 1f);
				shortWhistleTimer += dt;
				if (shortWhistleTimer >= ShortWhistleSec)
				{
					isShortWhistle = false;
					shortWhistleTimer = 0f;
					setVal("EPK_control.EXT_IN", 0f);
					setVal("EPK_Zvuk.EXT_IN", 0f);
				}

				currentLamp = lampCode;
				return;
			}

			bool lampChanged = currentLamp != -1 && currentLamp != lampCode;
			currentLamp = lampCode;

			if (epkEnabledEdge || lampChanged)
			{
				isShortWhistle = true;
				shortWhistleTimer = 0f;
				setVal("EPK_control.EXT_IN", 1f);
				setVal("EPK_Zvuk.EXT_IN", 1f);
				return;
			}

			bool shouldBlow = false;

			if (IsPeriodicActive(speedKmh, brakeCylinderPressure))
			{
				periodicTimer += dt;
				if (periodicTimer >= PeriodicIntervalSec)
				{
					shouldBlow = true;
					periodicTimer = 0f;
				}
			}
			else
			{
				periodicTimer = 0f;
			}

			if (shouldBlow && rbPressed)
			{
				shouldBlow = false;
			}

			if (shouldBlow)
			{
				isEpkBlowing = true;
			}

			if (isEpkBlowing)
			{
				setVal("EPK_control.EXT_IN", 1f);
				setVal("EPK_Zvuk.EXT_IN", 1f);
				epkTimer += dt;

				if (rbPressedEdge)
				{
					isEpkBlowing = false;
					epkTimer = 0f;
					periodicTimer = 0f;
					setVal("EPK_control.EXT_IN", 0f);
					setVal("EPK_Zvuk.EXT_IN", 0f);
				}
				else if (epkTimer >= EmergencyDelaySec)
				{
					isEmergency = true;
				}
			}
			else
			{
				setVal("EPK_control.EXT_IN", 0f);
				setVal("EPK_Zvuk.EXT_IN", 0f);
				epkTimer = 0f;
			}
		}

		private static bool IsPeriodicActive(float speedKmh, float brakeCylinderPressure)
		{
			if (speedKmh < StandstillSpeedKmh && brakeCylinderPressure >= StandstillBrakePressure)
			{
				return false;
			}

			return true;
		}
	}

	// Реальная логика ЭПК по ПТЭ РЖД — один в один из старого мода М62.
	// Кран ЭПК (kranEPK) здесь не участвует: его срыв обрабатывает
	// оркестратор в AlsnSystem до вызова Tick.
	public class RzdPteEpkLogic : IEpkLogic
	{
		private const float StandstillKmh = 5f;
		private const float SanctionStopKmh = 2f;
		private const float ShortWhistleTime = 1.2f;
		private const float CoastThrottle = 0.05f;

		private enum EState
		{
			Driving,
			Confirm,
			Autostop
		}

		private EState state = EState.Driving;
		private float stateTimer;
		private float timeToNextCheck;
		private float whistleTimer;
		private float rbHoldTimer;
		private int lastLamp = -1;
		private bool sanctionActive;
		// Флаг изменения состояния блокировки дросселя ЭПК: пишем в лог только
		// при переходе вкл/выкл, а не каждый тик.
		private bool epkThrottleZeroLogged;

		public bool Tripped { get { return state == EState.Autostop; } }

		private static int Strict(int lampCode)
		{
			switch (lampCode)
			{
				case AlsnLampCode.Yellow:
					return 1;
				case AlsnLampCode.YellowRed:
					return 2;
				case AlsnLampCode.Red:
					return 3;
				default:
					return 0;
			}
		}

		public void Reset()
		{
			state = EState.Driving;
			stateTimer = 0f;
			timeToNextCheck = 0f;
			whistleTimer = 0f;
			rbHoldTimer = 0f;
			lastLamp = -1;
			sanctionActive = false;
			epkThrottleZeroLogged = false;
		}

		public void Tick(int lampCode, float speedKmh, bool rbPressed, bool rbEdge, bool epkEnabledEdge, float brakeCylinderPressure, float throttleVal, bool shuntingMode, EpkConfig cfg, float dt, Action<string, float> setVal)
		{
			bool atStandstill = speedKmh < StandstillKmh && brakeCylinderPressure >= 1f;
			bool moving = speedKmh >= StandstillKmh;
			bool coasting = cfg.DisableOnCoast && moving && throttleVal < CoastThrottle;

			if (rbEdge)
			{
				rbHoldTimer = 0f;
			}
			else if (rbPressed)
			{
				rbHoldTimer += dt;
			}
			else
			{
				rbHoldTimer = 0f;
			}

			if (epkEnabledEdge && state != EState.Autostop && state != EState.Confirm && whistleTimer <= 0f)
			{
				setVal("EPK_control.EXT_IN", 1f);
				setVal("EPK_Zvuk.EXT_IN", 1f);
				whistleTimer = ShortWhistleTime;
			}

			if (state != EState.Autostop && cfg.SpeedSanctionEnabled && sanctionActive)
			{
				if (speedKmh >= (float)cfg.SpeedSanctionLimit)
				{
					if (!epkThrottleZeroLogged)
					{
						epkThrottleZeroLogged = true;
						TE3Log.Write("ЭПК", "санкция по скорости: дроссель обнулён");
					}
					setVal("throttle.EXT_IN", 0f);
				}
				else if (epkThrottleZeroLogged)
				{
					epkThrottleZeroLogged = false;
					TE3Log.Write("ЭПК", "санкция снята: дроссель разблокирован");
				}

				if (speedKmh < SanctionStopKmh)
				{
					sanctionActive = false;
				}
			}

			if (whistleTimer > 0f)
			{
				whistleTimer -= dt;
				if (whistleTimer <= 0f)
				{
					setVal("EPK_control.EXT_IN", 0f);
					setVal("EPK_Zvuk.EXT_IN", 0f);
				}
			}

			if (state == EState.Autostop)
			{
				setVal("EPK_control.EXT_IN", 1f);
				setVal("EPK_Zvuk.EXT_IN", 1f);
				setVal("TrainBrake.EXT_IN", 1f);
				setVal("throttle.EXT_IN", 0f);
				if (rbEdge && !moving)
				{
					sanctionActive = cfg.SpeedSanctionEnabled;
					state = EState.Driving;
					stateTimer = 0f;
					setVal("EPK_control.EXT_IN", 0f);
					setVal("EPK_Zvuk.EXT_IN", 0f);
				}

				return;
			}

			if (state == EState.Confirm)
			{
				setVal("EPK_control.EXT_IN", 1f);
				setVal("EPK_Zvuk.EXT_IN", 1f);
				if (rbEdge)
				{
					state = EState.Driving;
					stateTimer = 0f;
					setVal("EPK_control.EXT_IN", 0f);
					setVal("EPK_Zvuk.EXT_IN", 0f);
				}
				else
				{
					stateTimer += dt;
					if (stateTimer >= (float)cfg.ConfirmWindow)
					{
						if (moving)
						{
							state = EState.Autostop;
							stateTimer = 0f;
						}
						else
						{
							state = EState.Driving;
							stateTimer = 0f;
							timeToNextCheck = 0f;
							setVal("EPK_control.EXT_IN", 0f);
							setVal("EPK_Zvuk.EXT_IN", 0f);
						}
					}
				}

				return;
			}

			if (lastLamp >= 0 && lastLamp != lampCode)
			{
				if (lampCode == AlsnLampCode.White)
				{
					setVal("EPK_control.EXT_IN", 1f);
					setVal("EPK_Zvuk.EXT_IN", 1f);
					whistleTimer = ShortWhistleTime;
				}
				else if (lastLamp != AlsnLampCode.White)
				{
					int prevStrict = Strict(lastLamp);
					int newStrict = Strict(lampCode);
					if (newStrict > prevStrict)
					{
						setVal("EPK_control.EXT_IN", 1f);
						setVal("EPK_Zvuk.EXT_IN", 1f);
						state = EState.Confirm;
						stateTimer = 0f;
						lastLamp = lampCode;
						return;
					}

					if (newStrict < prevStrict)
					{
						setVal("EPK_control.EXT_IN", 1f);
						setVal("EPK_Zvuk.EXT_IN", 1f);
						whistleTimer = ShortWhistleTime;
					}
				}
			}

			lastLamp = lampCode;

			if (cfg.AntiHoldEnabled && moving && rbPressed && rbHoldTimer >= (float)cfg.RbHoldMax)
			{
				rbHoldTimer = 0f;
				setVal("EPK_control.EXT_IN", 1f);
				setVal("EPK_Zvuk.EXT_IN", 1f);
				state = EState.Confirm;
				stateTimer = 0f;
				return;
			}

			bool periodicAllowed = !atStandstill && !coasting;
			if (periodicAllowed)
			{
				if (lampCode == AlsnLampCode.White)
				{
					periodicAllowed = shuntingMode;
				}
				else if (lampCode != AlsnLampCode.Green && lampCode != AlsnLampCode.Yellow)
				{
					periodicAllowed = false;
				}
			}

			if (periodicAllowed)
			{
				timeToNextCheck += dt;
				float period = lampCode == AlsnLampCode.White ? (float)cfg.PeriodWhite : (float)cfg.PeriodGreenYellow;
				if (timeToNextCheck >= period)
				{
					timeToNextCheck = 0f;
					setVal("EPK_control.EXT_IN", 1f);
					setVal("EPK_Zvuk.EXT_IN", 1f);
					state = EState.Confirm;
					stateTimer = 0f;
				}
			}
		}
	}
}
