using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using LocoSim.Implementations;

using System.Runtime.CompilerServices;

namespace TE3Logic
{
	// Паспортный патч CCL-дефиниций в рантайме (гибридная схема тяги).
	//
	// Идея: всё, что в ванильной цепи настраивается числами, выставляется из
	// паспортных констант TractionModel при спавне секции — без перепаковки
	// ccl_bundle (279 МБ) и без Unity-редактора. Префаб становится паспортным,
	// а тумблер OwnTraction выбирает только то, кто считает силу: наша модель
	// (точно, линейный M(I), независимое возбуждение) или ванильная цепь
	// (приближённо, M~I² — структурно не лечится, см. TractionOverride).
	//
	// Что правится (всё — поля impl-объектов, меняемые напрямую):
	//   TractionMotorSet: motorTorqueFactor (kФ в точке номинала),
	//     motorResistance + externalResistance (Rпост=0,48 Ом, греет только
	//     первое), maxAmpsPerTm-окружение (maxMotorRpm, transitionMaxAmps,
	//     пороги перегрева), configurations (через FieldSteps).
	//   TractionGenerator: maxVoltage 820 В, maxAmps 2455 А (паспорт МПТ-99/47;
	//     в бандле стояли 890/2500 "с запасом").
	// Что НЕ трогается сознательно:
	//   дизель (PatchDiesel в TractionOverride уже переводит 400/850),
	//   rpmToPowerCurve (влияет на расход топлива),
	//   throttlePower gamma/notches (в бандле уже 16/1.0),
	//   сцепление/буксование (уровень тележек, отдельная настройка).
	public static class CclPassportPatch
	{
		// Слабая таблица «уже настроено»: ключ — SimComponent (не
		// UnityEngine.Object), поэтому мёртвые не отличить. Раньше была сильная
		// HashSet<object> — компоненты всех вагонов сессии висели в памяти
		// до конца игры (SimPortReader держит flow следом).
		private static readonly ConditionalWeakTable<object, object> done =
			new ConditionalWeakTable<object, object>();

		// Пометка «уже настроено». Add бросает ArgumentException, если ключ
		// уже есть (в .NET 4.x у ConditionalWeakTable нет индексатора), а
		// исключение из Apply отменяет весь патч.
		private static void MarkDone(object comp)
		{
			object existing;
			if (done.TryGetValue(comp, out existing))
			{
				return;
			}
			try
			{
				done.Add(comp, comp);
			}
			catch (ArgumentException)
			{
			}
		}

		private static FieldInfo MotorTorqueFactorField;
		private static FieldInfo MotorResistanceField;
		private static FieldInfo ExternalResistanceField;
		private static FieldInfo MaxMotorRpmField;
		private static FieldInfo TransitionMaxAmpsField;
		private static FieldInfo OverheatThresholdField;
		private static FieldInfo OverheatMaxTimeField;
		private static FieldInfo GenMaxVoltageField;
		private static FieldInfo GenMaxAmpsField;
		private static bool fieldsResolved;

		public static bool AppliedTo(TrainCar car)
		{
			if (car == null)
			{
				return true;
			}
			object flow;
			if (!SimPortReader.TryGetFlow(car, out flow) || flow == null)
			{
				return false;
			}
			FieldInfo compsField = flow.GetType().GetField("OrderedSimComps",
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			IList comps = compsField != null ? compsField.GetValue(flow) as IList : null;
			if (comps == null)
			{
				return false;
			}
			for (int i = 0; i < comps.Count; i++)
			{
				if (comps[i] is TractionMotorSet || comps[i] is TractionGenerator)
				{
					return true;
				}
			}
			return false;
		}

		// Возвращает true, когда sim найден и обработан (повторять не надо).
		// Вызывается из мест, работающих при любом OwnTraction: Calibrate
		// крутится только при включённой своей тяге, а префаб должен быть
		// паспортным всегда.
		public static bool Apply(TrainCar car, TractionModel model)
		{
			if (car == null || model == null)
			{
				return true;
			}
			ResolveFields();
			object flow;
			if (!SimPortReader.TryGetFlow(car, out flow) || flow == null)
			{
				return false;
			}
			FieldInfo compsField = flow.GetType().GetField("OrderedSimComps",
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			IList comps = compsField != null ? compsField.GetValue(flow) as IList : null;
			if (comps == null)
			{
				return false;
			}
			for (int i = 0; i < comps.Count; i++)
			{
				object comp = comps[i];
				object mark;
				if (comp == null
					|| (done.TryGetValue(comp, out mark) && mark != null))
				{
					continue;
				}
				TractionMotorSet set = comp as TractionMotorSet;
				if (set != null)
				{
					MarkDone(comp);
					PatchMotorSet(set, model);
					FieldSteps.ApplyTo(set, car);
					continue;
				}
				TractionGenerator gen = comp as TractionGenerator;
				if (gen != null)
				{
					MarkDone(comp);
					PatchGenerator(gen, model);
				}
			}
			return true;
		}

		private static void ResolveFields()
		{
			if (fieldsResolved)
			{
				return;
			}
			fieldsResolved = true;
			BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
			Type setType = typeof(TractionMotorSet);
			MotorTorqueFactorField = setType.GetField("motorTorqueFactor", flags);
			MotorResistanceField = setType.GetField("motorResistance", flags);
			ExternalResistanceField = setType.GetField("externalResistance", flags);
			MaxMotorRpmField = setType.GetField("maxMotorRpm", flags);
			TransitionMaxAmpsField = setType.GetField("transitionMaxAmps", flags);
			OverheatThresholdField = setType.GetField("overheatingTemperatureThreshold", flags);
			OverheatMaxTimeField = setType.GetField("overheatingMaxTime", flags);
			Type genType = typeof(TractionGenerator);
			GenMaxVoltageField = genType.GetField("maxVoltage", flags);
			GenMaxAmpsField = genType.GetField("maxAmps", flags);
		}

		private static void PatchMotorSet(TractionMotorSet set, TractionModel model)
		{
			// kФ в точке номинала: M(815 А) = 815·kФ. Банки K=0,00586 уже
			// в бандле, enforcing для страховки от правок префаба.
			SetFloat(MotorTorqueFactorField, set, 0.00586f, "ТЯГА", "tm.kФ");
			SetFloat(MotorResistanceField, set, 0.015f, "ТЯГА", "tm.Rякоря");
			SetFloat(ExternalResistanceField, set, 0.15f, "ТЯГА", "tm.Rдоб");
			SetFloat(MaxMotorRpmField, set, model.MotorMaxRpm, "ТЯГА", "tm.maxRpm");
			SetFloat(TransitionMaxAmpsField, set, 1200f, "ТЯГА", "tm.переходI");
			SetFloat(OverheatThresholdField, set, 120f, "ТЯГА", "tm.перегрев");
			SetFloat(OverheatMaxTimeField, set, 5f, "ТЯГА", "tm.перегревС");
		}

		private static void PatchGenerator(TractionGenerator gen, TractionModel model)
		{
			SetFloat(GenMaxVoltageField, gen, model.GeneratorMaxVoltageV, "ТЯГА", "ген.Umax");
			SetFloat(GenMaxAmpsField, gen, model.GeneratorContinuousCurrentA, "ТЯГА", "ген.Imax");
		}

		private static void SetFloat(FieldInfo field, object target, float value,
			string tag, string name)
		{
			if (field == null || target == null)
			{
				return;
			}
			try
			{
				if (field.FieldType != typeof(float))
				{
					return;
				}
				float old = (float)field.GetValue(target);
				if (Math.Abs(old - value) < 0.0001f)
				{
					return;
				}
				field.SetValue(target, value);
				TE3Log.Write(tag, "паспорт: " + name + " " + old.ToString("F3")
					+ " -> " + value.ToString("F3"));
			}
			catch (Exception ex)
			{
				TE3Log.Write(tag, "паспорт: " + name + " не выставлен: "
					+ ex.GetType().Name);
			}
		}
	}
}
