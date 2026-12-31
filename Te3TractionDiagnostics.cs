using System;
using System.Collections.Generic;
using System.Text;
using DV.Simulation.Cars;
using UnityEngine;
using DV;

namespace TE3Logic
{
	// Всесторонняя диагностика цепочек тяги ТЭ-3.
	//
	// Проверяет каждую секунду на всех секциях:
	//   - состояние ключа ЭПК и предохранителя (EPK_FUSE, kluchEPK)
	//   - наличие блокировки 367 (кто ведущая по ручке)
	//   - значение порта throttle.EXT_IN (дроссель)
	//   - значение порта reverser.EXT_IN / Control_EXT_IN
	//   - тумблеры Общее управление / Управление машинами
	//   - состояние контакторов (Cont_RU1, Cont_RU5 и т.д.)
	//   - состояние дизеля (engineOn, coldStall, fuel cutoff)
	//   - роль секции (ведущая/ведомая), команда из какой кабины
	//   - OwnTraction, состояние TractionOverride
	//
	// Лог пишется только при изменении любого значения, чтобы не спамить.
	public class Te3TractionDiagnostics : MonoBehaviour
	{
		private const float Interval = 1f;
		private float next;
		private const float SlowFrameSeconds = 0.05f;
		private float nextSlowFrameLog;
		private int lastGcCount;

		private class SectionSnapshot
		{
			public TrainCar car;
			public string name;
			public bool epkKey;
			public bool epkFuse;
			public bool cutoutInstalled;
			public float throttle;
			public float reverser;
			public bool obshee;
			public bool mashinami;
			public bool engineOn;
			public bool coldStall;
			public bool fuelCutoff;
			public bool isLeading;
			public bool ownTractionActive;
			public string commandSource;
			public string contactorStates; // строка состояний контактов
			public float tmTorqueOut; // момент на валу ТЭД (tm.TORQUE_OUT)
			public float tractionTorqueIn; // момент на входе трансмиссии (traction.TORQUE_IN)
			public float gearTorqueOut; // момент на выходе редуктора (transmission.TORQUE_OUT)
			public int motorCutoutMask;
			public float workingMotors;
			public float drivingForceN;
			public float handbrake;
			public float brakeCylinder;
			public float totalAmps; // суммарный ток ТЭД (tm.TOTAL_AMPS)
			public float genVolts; // напряжение генератора (tractionGenerator.VOLTAGE)
			public int notch; // позиция регулятора (0-16)
			public string direction; // направление тяги: "вперёд", "назад", "нейтраль"
			public bool facingBackward; // секция смотрит назад (хвостовая в MU)
			public float speedKmh; // скорость секции
		}

		private readonly List<SectionSnapshot> lastSnapshots = new List<SectionSnapshot>();

		private void Update()
		{
			if (!TE3Log.Verbose)
				return;
			if (WorldStreamingInit.IsLoaded)
				LogSlowFrame();
			if (Time.unscaledTime < next)
				return;
			next = Time.unscaledTime + Interval;

			var snaps = new List<SectionSnapshot>();
			Te3Sections.ForEachCar(c => CollectSnapshot(c, snaps));

			// Сортируем по имени для стабильности лога
			snaps.Sort((a, b) => string.CompareOrdinal(a.name, b.name));

			// Сравниваем с предыдущим снимком — пишем только при изменении
			bool changed = snaps.Count != lastSnapshots.Count;
			if (!changed)
			{
				for (int i = 0; i < snaps.Count; i++)
				{
					if (!Equals(snaps[i], lastSnapshots[i]))
					{
						changed = true;
						break;
					}
				}
			}

			if (changed)
			{
				var sb = new StringBuilder(512);
				sb.Append("ТЯГА-ДИАГ sections=").Append(snaps.Count);
				for (int i = 0; i < snaps.Count; i++)
				{
					var s = snaps[i];
					sb.Append(" | ")
						.Append(s.name)
						.Append(" ЭПК=").Append(s.epkKey ? "1" : "0")
						.Append(" Предохр=").Append(s.epkFuse ? "1" : "0")
						.Append(" 367=").Append(s.cutoutInstalled ? "вставлена" : "снята")
						.Append(" дроссель=").Append(float.IsNaN(s.throttle) ? "нет" : s.throttle.ToString("F2"))
						.Append(" рев=").Append(float.IsNaN(s.reverser) ? "нет" : s.reverser.ToString("F2"))
						.Append(" об=").Append(s.obshee ? "1" : "0")
						.Append(" маш=").Append(s.mashinami ? "1" : "0")
						.Append(" диз=").Append(s.engineOn ? "1" : "0")
						.Append(" холод=").Append(s.coldStall ? "1" : "0")
						.Append(" отклТопл=").Append(s.fuelCutoff ? "1" : "0")
						.Append(" роль=").Append(s.isLeading ? "А" : "Б")
						.Append(" своиТяга=").Append(s.ownTractionActive ? "1" : "0")
						.Append(" команды=").Append(s.commandSource ?? "-")
						.Append(" конт=").Append(s.contactorStates ?? "-")
						.Append(" моментТЭД=").Append(float.IsNaN(s.tmTorqueOut) ? "нет" : s.tmTorqueOut.ToString("F0"))
						.Append(" моментТяга=").Append(float.IsNaN(s.tractionTorqueIn) ? "нет" : s.tractionTorqueIn.ToString("F0"))
						.Append(" моментРед=").Append(float.IsNaN(s.gearTorqueOut) ? "нет" : s.gearTorqueOut.ToString("F0"))
						.Append(" Iсум=").Append(float.IsNaN(s.totalAmps) ? "нет" : s.totalAmps.ToString("F0"))
						.Append(" Uген=").Append(float.IsNaN(s.genVolts) ? "нет" : s.genVolts.ToString("F0"))
						.Append(" ноч=").Append(s.notch);
				}
				TE3Log.WriteFile("ТЯГА-ДИАГ", sb.ToString());
			}

			// Динамические значения пишем каждый такт статической диагностики тоже
			LogDynamic(snaps);

			lastSnapshots.Clear();
			lastSnapshots.AddRange(snaps);
		}

		private void LogSlowFrame()
		{
			int gcCount = GC.CollectionCount(0);
			if (Time.unscaledDeltaTime >= SlowFrameSeconds && Time.unscaledTime >= nextSlowFrameLog)
			{
				nextSlowFrameLog = Time.unscaledTime + 0.75f;
				TE3Log.WriteFile("КАДР", (Time.unscaledDeltaTime * 1000f).ToString("F1") + " мс"
					+ " | сборок GC=" + (gcCount - lastGcCount)
					+ " | " + (Te3Net.IsClient ? "клиент" : Te3Net.MultiplayerActive ? "хост" : "соло"));
			}
			lastGcCount = gcCount;
		}

		// Общий снимок моментов, тока и напряжения по секциям.
		private void LogDynamic(List<SectionSnapshot> snaps)
		{
			if (snaps.Count == 0)
			{
				return;
			}
			var sb = new StringBuilder(256);
			sb.Append("ТЯГА-ДИНАМИКА sections=").Append(snaps.Count);
			for (int i = 0; i < snaps.Count; i++)
			{
				var s = snaps[i];
				sb.Append(" | ")
					.Append(s.name).Append('#').Append(s.car.GetInstanceID())
					.Append(" омники_откл=").Append(Convert.ToString(s.motorCutoutMask, 2).PadLeft(3, '0'))
					.Append(" ТЭД_раб=").Append(float.IsNaN(s.workingMotors) ? "нет" : s.workingMotors.ToString("F0"))
					.Append(" силаН=").Append(s.drivingForceN.ToString("F0"))
					.Append(" ручник=").Append(s.handbrake.ToString("F2"))
					.Append(" ТЦ=").Append(s.brakeCylinder.ToString("F2"))
					.Append(" моментТЭД=").Append(float.IsNaN(s.tmTorqueOut) ? "нет" : s.tmTorqueOut.ToString("F0"))
					.Append(" моментТяга=").Append(float.IsNaN(s.tractionTorqueIn) ? "нет" : s.tractionTorqueIn.ToString("F0"))
					.Append(" моментРед=").Append(float.IsNaN(s.gearTorqueOut) ? "нет" : s.gearTorqueOut.ToString("F0"))
					.Append(" Iсум=").Append(float.IsNaN(s.totalAmps) ? "нет" : s.totalAmps.ToString("F0"))
					.Append(" Uген=").Append(float.IsNaN(s.genVolts) ? "нет" : s.genVolts.ToString("F0"))
					.Append(" дроссель=").Append(float.IsNaN(s.throttle) ? "нет" : s.throttle.ToString("F2"))
					.Append(" рев=").Append(float.IsNaN(s.reverser) ? "нет" : s.reverser.ToString("F2"))
					.Append(" напр=").Append(s.direction ?? "?")
					.Append(" хвост=").Append(s.facingBackward ? "1" : "0")
					.Append(" скорость=").Append(float.IsNaN(s.speedKmh) ? "нет" : s.speedKmh.ToString("F1"))
					.Append(" ноч=").Append(s.notch);
			}
			TE3Log.WriteFile("ТЯГА-ДИНАМИКА", sb.ToString());
		}

		// Сбор полного снимка состояния секции для диагностики
		private void CollectSnapshot(TrainCar c, List<SectionSnapshot> snaps)
		{
			if (c == null || !TE3PatchCache.IsTE3Name(c.name))
			{
				return;
			}
			var b = c.GetComponent<TE3_395_Behavior>();
			if (b == null || !b.SectionReady)
			{
				return;
			}
			var snap = new SectionSnapshot { car = c, name = Te3Sections.Name(c) };
			snap.motorCutoutMask = FieldSteps.ReadCutoutMask(c);
			snap.workingMotors = SimPortReader.TryGet(c, "tm.WORKING_TRACTION_MOTORS", out var workingMotors)
				? workingMotors.Get() : float.NaN;
			snap.drivingForceN = c.GetComponentInChildren<SimController>()?.drivingForce?.generatedForce ?? float.NaN;
			snap.handbrake = c.brakeSystem?.handbrakePosition ?? float.NaN;
			snap.brakeCylinder = c.brakeSystem?.brakeCylinderPressure ?? float.NaN;
			snaps.Add(snap);

			// EPK
			try
			{
				FastPort epkKeyPort = null;
				if (!SimPortReader.TryGet(c, "kluchEPK.EXT_IN", out epkKeyPort))
				{
					SimPortReader.TryGet(c, "Kluch_EPK.EXT_IN", out epkKeyPort);
				}
				snap.epkKey = epkKeyPort != null && epkKeyPort.Get() >= 0.5f;

				FastPort epkFusePort = null;
				if (!SimPortReader.TryGet(c, "EPK_FUSE.EXT_IN", out epkFusePort))
				{
					SimPortReader.TryGet(c, "EPK_Fuse.EXT_IN", out epkFusePort);
				}
				snap.epkFuse = epkFusePort != null && epkFusePort.Get() >= 0.5f;
			}
			catch { }

			// Блокировка 367
			snap.cutoutInstalled = DetachableHandle.CutoutHandleInstalled(c);

			// Дроссель, реверсор и моменты на всех этапах цепи передачи
			try
			{
				FastPort throttlePort = null;
				SimPortReader.TryGet(c, "throttle.EXT_IN", out throttlePort);
				snap.throttle = throttlePort != null ? throttlePort.Get() : float.NaN;

				FastPort revPort = null;
				if (!SimPortReader.TryGet(c, "reverser.Control_EXT_IN", out revPort)
					&& !SimPortReader.TryGet(c, "ext_reverser.EXT_IN", out revPort))
				{
					SimPortReader.TryGet(c, "reverser.EXT_IN", out revPort);
				}
				snap.reverser = revPort != null ? revPort.Get() : float.NaN;

				// Направление тяги и ориентация секции
				try
				{
					snap.facingBackward = Te3Sections.IsFacingBackward(c);
					float rev = snap.reverser;
					if (float.IsNaN(rev))
					{
						snap.direction = "нейтраль";
					}
					else if (Mathf.Abs(rev - 0.5f) < 0.05f)
					{
						snap.direction = "нейтраль";
					}
					else if (rev > 0.5f)
					{
						snap.direction = snap.facingBackward ? "назад(физ.вперёд)" : "вперёд";
					}
					else
					{
						snap.direction = snap.facingBackward ? "вперёд(физ.назад)" : "назад";
					}
				}
				catch { }

				// Скорость секции
				try
				{
					FastPort speedPort = null;
					if (SimPortReader.TryGet(c, "traction.WHEEL_SPEED_KMH_EXT_IN", out speedPort)
						|| SimPortReader.TryGet(c, "traction.WHEEL_SPEED_KMH", out speedPort))
					{
						snap.speedKmh = speedPort != null ? speedPort.Get() : float.NaN;
					}
				}
				catch { }

				// Моменты на всех этапах цепи передачи
				FastPort tmTorqueOutPort = null;
				SimPortReader.TryGet(c, "tm.TORQUE_OUT", out tmTorqueOutPort);
				snap.tmTorqueOut = tmTorqueOutPort != null ? tmTorqueOutPort.Get() : float.NaN;

				FastPort tractionTorqueInPort = null;
				SimPortReader.TryGet(c, "traction.TORQUE_IN", out tractionTorqueInPort);
				snap.tractionTorqueIn = tractionTorqueInPort != null ? tractionTorqueInPort.Get() : float.NaN;

				FastPort gearTorqueOutPort = null;
				SimPortReader.TryGet(c, "transmission.TORQUE_OUT", out gearTorqueOutPort);
				snap.gearTorqueOut = gearTorqueOutPort != null ? gearTorqueOutPort.Get() : float.NaN;

				FastPort totalAmpsPort = null;
				SimPortReader.TryGet(c, "tm.TOTAL_AMPS", out totalAmpsPort);
				snap.totalAmps = totalAmpsPort != null ? totalAmpsPort.Get() : float.NaN;

				FastPort genVoltsPort = null;
				SimPortReader.TryGet(c, "tractionGenerator.VOLTAGE", out genVoltsPort);
				snap.genVolts = genVoltsPort != null ? genVoltsPort.Get() : float.NaN;

				// Позиция регулятора (notch 0-16)
				FastPort notchPort = null;
				SimPortReader.TryGet(c, "throttlePower.NOTCH", out notchPort);
				if (notchPort != null)
				{
					snap.notch = Mathf.RoundToInt(notchPort.Get() * 16f);
				}
				else
				{
					snap.notch = Mathf.RoundToInt(snap.throttle * 16f);
				}
			}
			catch { }

			// Тумблеры
			try
			{
				FastPort obshee = null, mash = null;
				if (!SimPortReader.TryGet(c, "Upravlenie_Obshee.EXT_IN", out obshee))
				{
					SimPortReader.TryGet(c, "Upravlenie_Obshee", out obshee);
				}
				if (!SimPortReader.TryGet(c, "Upravlenie_Mashinami.EXT_IN", out mash))
				{
					SimPortReader.TryGet(c, "Upravlenie_Mashinami", out mash);
				}
				snap.obshee = obshee != null && obshee.Get() > 0.5f;
				snap.mashinami = mash != null && mash.Get() > 0.5f;
			}
			catch { }

			// Дизель и защита
			try
			{
				snap.engineOn = b.DiagReadEngineOn();
				snap.coldStall = b.DiagGetColdStallActive();
				snap.fuelCutoff = b.DiagGetFuelCutoffApplied();
			}
			catch { }

			// Роль и источник команд
			snap.isLeading = b.DiagIsLeadingSection();
			snap.commandSource = b.DiagDescribeCommandSource();

			// OwnTraction
			try
			{
				var own = b.DiagGetOwnTraction();
				snap.ownTractionActive = own != null && own.IsActive;
			}
			catch { }

			// Контакторы
			snap.contactorStates = b.DiagGetContactorStates();
		}

		private static bool Equals(SectionSnapshot a, SectionSnapshot b)
		{
			if (a == null || b == null) return a == b;
			return a.epkKey == b.epkKey
				&& a.epkFuse == b.epkFuse
				&& a.cutoutInstalled == b.cutoutInstalled
				&& Mathf.Approximately(a.throttle, b.throttle)
				&& Mathf.Approximately(a.reverser, b.reverser)
				&& a.obshee == b.obshee
				&& a.mashinami == b.mashinami
				&& a.engineOn == b.engineOn
				&& a.coldStall == b.coldStall
				&& a.fuelCutoff == b.fuelCutoff
				&& a.isLeading == b.isLeading
				&& a.ownTractionActive == b.ownTractionActive
				&& string.Equals(a.commandSource, b.commandSource)
				&& string.Equals(a.contactorStates, b.contactorStates)
				&& string.Equals(a.direction, b.direction)
				&& a.facingBackward == b.facingBackward;
		}
	}
}
