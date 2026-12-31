using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DV.Simulation.Cars;
using LocoSim.Implementations;
using UnityEngine;

namespace TE3Logic
{
	// Калибровка дизеля и симуляции ТЭ-3.
	//
	// Выделен из TractionOverride для разделения ответственности:
	// TractionOverride отвечает за расчёт тяги и запись момента,
	// а Te3TractionCalibration — за настройку параметров дизеля
	// и чтение игровых значений для сверки с паспортом.
	public class Te3TractionCalibration
	{
		private readonly TrainCar car;
		private readonly TractionModel model;

		private object dieselComponent;
		private bool dieselPatched;
		private bool dieselTried;
		private float simIdleRpm;
		private float simMaxRpm;

		public Te3TractionCalibration(TrainCar car, TractionModel model)
		{
			this.car = car;
			this.model = model;
		}

		public bool Calibrated { get; private set; }
		public float SimIdleRpm => simIdleRpm;
		public float SimMaxRpm => simMaxRpm;

		// Читает игровые числа, чтобы доложить о расхождении с
		// паспортом, но в модель их не подставляем: подгонка модели под
		// префаб и была причиной всей путаницы.
		public void Calibrate()
		{
			if (Calibrated)
			{
				return;
			}
			Calibrated = true;
			FastPort gear = FindPort(GearRatioPortIds);
			FastPort maxRpm = FindPort(MaxRpmPortIds);
			FastPort idleNorm = FindPort(IdleRpmNormPortIds);
			FastPort maxAmps = FindPort(MaxAmpsPerTmPortIds);
			model.ConfigureFromSim(
				gear != null ? gear.Get() : 0f,
				maxRpm != null ? maxRpm.Get() : 0f,
				idleNorm != null ? idleNorm.Get() : 0f,
				maxAmps != null ? maxAmps.Get() : 0f,
				0f, 0f, 0f);
			simIdleRpm = model.SimEngineRpmIdle;
			simMaxRpm = model.SimEngineRpmMax;
			TE3Log.Write("ТЯГА", model.Describe());
			TE3Log.Write("ТЯГА", "префаб: редуктор=" + model.SimGearRatio.ToString("F4")
				+ " дизель=" + simIdleRpm.ToString("F0") + ".." + simMaxRpm.ToString("F0")
				+ " об/мин, ток ТЭД=" + model.SimMaxAmpsPerMotorA.ToString("F0") + " А"
			+ " — паспорт: редуктор " + model.GearRatio.ToString("F4")
				+ ", " + model.EngineRpmIdle.ToString("F0") + ".." + model.EngineRpmMax.ToString("F0")
				+ " об/мин, " + model.MotorRatedCurrentA.ToString("F0") + " А. Модель оставлена паспортной");

			// Гибрид: паспортные числа в префаб (мотор-комплект, генератор,
			// ступени поля) — без перепаковки бандла. Дизель правит PatchDiesel.
			CclPassportPatch.Apply(car, model);
			PatchDiesel();
		}

		// Дизель 2Д100: холостой 400, рабочий максимум 850. В префабе стоит
		// 315 и 950 — это ровно то, на что жаловались: обороты не те и
		// тяга не та. Поля у DieselEngineDirect приватные и меняемые,
		// поэтому правим их напрямую. Мощностную характеристику не трогаем:
		// она влияет на расход топлива, а не на тягу.
		public void PatchDiesel()
		{
			if (dieselPatched || dieselTried)
			{
				return;
			}
			dieselTried = true;
			dieselComponent = FindDiesel();
			if (dieselComponent == null)
			{
				TE3Log.Write("ТЯГА", "дизель не найден, обороты остаются игровыми");
				return;
			}
			Type type = dieselComponent.GetType();
			FieldInfo idleField = type.GetField("engineRpmIdle",
				BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
			FieldInfo maxField = type.GetField("engineRpmMax",
				BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
			if (idleField == null || maxField == null)
			{
				TE3Log.Write("ТЯГА", "у дизеля нет полей оборотов, остаются игровые");
				return;
			}
			try
			{
				idleField.SetValue(dieselComponent, model.EngineRpmIdle);
				maxField.SetValue(dieselComponent, model.EngineRpmMax);
				dieselPatched = true;
				TE3Log.Write("ТЯГА", "дизель переведён на паспорт: "
					+ simIdleRpm.ToString("F0") + ".." + simMaxRpm.ToString("F0")
					+ " -> " + model.EngineRpmIdle.ToString("F0") + ".."
					+ model.EngineRpmMax.ToString("F0") + " об/мин");
			}
			catch (Exception ex)
			{
				TE3Log.Write("ТЯГА", "дизель не переведён: " + ex.GetType().Name
					+ ", обороты остаются игровыми");
			}
		}

		// Дизель — не MonoBehaviour, а SimComponent: обычным поиском по
		// детям секции его не найти, отсюда и было «дзель не найден».
		// SimComponent живут в списке SimulationFlow.OrderedSimComps,
		// поэтому идём по нему и сверяем имя типа.
		private object FindDiesel()
		{
			object candidate;
			if (SimPortReader.TryGetFlow(car, out candidate) && candidate != null)
			{
				FieldInfo compsField = candidate.GetType().GetField("OrderedSimComps",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				IList comps = compsField != null ? compsField.GetValue(candidate) as IList : null;
				if (comps != null)
				{
					for (int i = 0; i < comps.Count; i++)
					{
						if (comps[i] != null && comps[i].GetType().Name == "DieselEngineDirect")
						{
							return comps[i];
						}
					}
				}
			}
			return null;
		}

		public float SimGearRatio()
		{
			FastPort gear = FindPort(GearRatioPortIds);
			return gear != null ? gear.Get() : 0f;
		}

		// --- Помощники для работы с портами ---

		private FastPort FindPort(string[] ids)
		{
			for (int i = 0; i < ids.Length; i++)
			{
				FastPort port;
				if (SimPortReader.TryGet(car, ids[i], out port))
				{
					return port;
				}
			}
			return null;
		}

		private static readonly string[] GearRatioPortIds = { "transmission.GEAR_RATIO" };
		private static readonly string[] MaxRpmPortIds = { "de.MAX_RPM" };
		private static readonly string[] IdleRpmNormPortIds = { "de.IDLE_RPM_NORMALIZED" };
		private static readonly string[] MaxAmpsPerTmPortIds = { "tm.MAX_AMPS_PER_TM" };
	}
}
