using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace TE3Logic
{
	// Провайдер сигналов сигнального мода (DVSignals: Signals.Game) ЧЕРЕЗ
	// РЕФЛЕКСИЮ. Ни одной прямой ссылки на Signals.* — если мода нет,
	// сборка грузится штатно и код огня берётся из SignBasedAlsnProvider.
	//
	// Так сделано в старом моде М62: основная dll о сигнальном моде не
	// знает ничего, все типы ищутся в рантайме по имени.
	public sealed class AlsnSignalsProvider : IAlsnLampProvider
	{
		private sealed class PerCar
		{
			public int LastResolvedLamp = -1;
			public object LastResolvedSignal;
			public object LastResolvedPassedStop;
			public string LastResolvedReason;
			public readonly AlsnDirectionHelper Direction = new AlsnDirectionHelper();
			public object PrevNext;
			public RailTrack StopApproachTrack;
			public bool StopApproachOut;
			public double StopApproachSignalSpan;
			public double StopApproachBogieSpan;
			public object PrevNextLogged;
			public object PassedStop;
			// Позиция проеханного запрещающего в момент фиксации.
			// Память красного отпускаем, когда он остался далеко за кормой
			// (см. PassedReleaseM), а не когда он "разрешится" сам: занятый
			// нами же блок за спиной красным и останется, иначе красный
			// залипал бы навсегда при зелёных впереди.
			public Vector3 PassedPos;
			public bool PassedPosKnown;
		}

		// Сигнал впереди считается "своим", если он по ходу движения.
		// Порог как у М62: косинус угла между направлением поезда и
		// направлением на сигнал.
		private const float AheadDotThreshold = 0.15f;
		// Дальше этого расстояния за кормой проеханный запрещающий
		// отпускаем и показываем следующий сигнал (блок-релиз игрового
		// компромисса: настоящий АЛСН держал бы красный до следующего кода).
		private const float PassedReleaseM = 250f;
		// Сколько попыток пропускаем сигналы сзади (ignoreController).
		private const int MaxSkipAttempts = 16;

		private struct LampProfile
		{
			public bool HasGreen;
			public bool HasYellow;
			public bool HasRed;
		}

		private readonly Dictionary<TrainCar, PerCar> cars = new Dictionary<TrainCar, PerCar>();
		private float lastPruneTime = -100f;

		private readonly Type trackDirectionType;
		private readonly MethodInfo getTracksMethod;
		private readonly Func<bool> ruCabActive;
		private readonly MethodInfo ruCabRead;
		private bool ruCabReadFailedLogged;
		private bool ruCabReadLogged;
		private readonly MethodInfo getControllerSignalMethod;
		private readonly PropertyInfo signalControllerProp;
		private readonly PropertyInfo signalPlacementProp;
		private readonly FieldInfo placementTrackField;
		private readonly FieldInfo placementDirectionField;
		private readonly FieldInfo placementSpanField;
		private readonly PropertyInfo controllerExistsProp;
		private readonly FieldInfo controllerTypeField;
		private readonly PropertyInfo signalManagerRunningProp;
		private readonly PropertyInfo signalManagerInstanceProp;
		private readonly PropertyInfo allControllersProp;
		private readonly FieldInfo controllerInfoSignalField;
		private readonly FieldInfo controllerInfoDeadEndField;
		private readonly FieldInfo controllerInfoSelfLoopField;
		private readonly FieldInfo controllerInfoSignalDirectionField;
		private readonly PropertyInfo isOffProp;
		private readonly PropertyInfo isShuntingProp;
		private readonly PropertyInfo currentAspectProp;
		private readonly PropertyInfo signalDefinitionProp;
		private readonly PropertyInfo aspectIdProp;
		private readonly PropertyInfo aspectDisallowProp;
		private readonly MethodInfo aspectGetDefinitionMethod;
		private readonly FieldInfo defOnLightsField;
		private readonly FieldInfo defBlinkingLightsField;
		private readonly FieldInfo defLightSequencesField;
		private readonly FieldInfo lightColourField;
		private readonly FieldInfo sequenceLightsField;

		public AlsnSignalsProvider(Assembly signalsGame)
		{
			Type trackWalkerType = signalsGame.GetType("Signals.Game.Railway.TrackWalker");
			trackDirectionType = signalsGame.GetType("Signals.Game.TrackDirection");
			// Spacing-сигналы обычные поезда обязаны соблюдать (вики
			// DVSignals), а чистый Main их пропускает. Поэтому идём
			// расширенным ходоком; если его нет в этой версии мода —
			// откатываемся на обычный Main (поведение как раньше).
			getTracksMethod = FindMethod(trackWalkerType, "GetTracksUntilMainOrSpacingSignal", 4)
				?? FindMethod(trackWalkerType, "GetTracksUntilMainSignal", 4);
			Type ruCabRoute = FindAssembly("RuSignals")?.GetType("RuSignals.CabRoute");
			ruCabRead = FindMethod(ruCabRoute, "Read", 7);
			var activeGetter = ruCabRoute?.GetProperty("Active", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
			if (activeGetter != null)
				ruCabActive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), activeGetter);
			Type controllerType = signalsGame.GetType("Signals.Game.Controllers.BasicSignalController");
			getControllerSignalMethod = controllerType.GetMethod("GetControllerSignal",
				BindingFlags.Public | BindingFlags.Instance);
			controllerExistsProp = controllerType.GetProperty("Exists",
				BindingFlags.Public | BindingFlags.Instance);
			// Type — публичное ПОЛЕ (public SignalType Type), не свойство:
			// через GetProperty его не видно, отсюда был «тип=?» в логе.
			controllerTypeField = controllerType.GetField("Type",
				BindingFlags.Public | BindingFlags.Instance);
			Type controllerInfoType = trackWalkerType.GetNestedType("ControllerInfo");
			controllerInfoSignalField = controllerInfoType.GetField("Signal");
			controllerInfoDeadEndField = controllerInfoType.GetField("IsDeadEnd");
			controllerInfoSelfLoopField = controllerInfoType.GetField("IsSelfLoop");
			controllerInfoSignalDirectionField = controllerInfoType.GetField("SignalDirection");
			Type signalType = signalsGame.GetType("Signals.Game.Signal");
			signalControllerProp = signalType.GetProperty("Controller");
			signalPlacementProp = controllerType.GetProperty("PlacementInfo");
			Type placementType = signalsGame.GetType("Signals.Game.SignalPlacementInfo");
			placementTrackField = placementType?.GetField("Track");
			placementDirectionField = placementType?.GetField("Direction");
			placementSpanField = placementType?.GetField("Span");
			isOffProp = signalType.GetProperty("IsOff", BindingFlags.Public | BindingFlags.Instance);
			isShuntingProp = signalType.GetProperty("IsShunting", BindingFlags.Public | BindingFlags.Instance);
			currentAspectProp = signalType.GetProperty("CurrentAspect", BindingFlags.Public | BindingFlags.Instance);
			signalDefinitionProp = signalType.GetProperty("Definition", BindingFlags.Public | BindingFlags.Instance);
			Type aspectType = signalsGame.GetType("Signals.Game.Aspects.IAspect");
			aspectIdProp = aspectType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
			aspectDisallowProp = aspectType.GetProperty("DisallowPassing", BindingFlags.Public | BindingFlags.Instance);
			aspectGetDefinitionMethod = aspectType.GetMethod("GetDefinition", BindingFlags.Public | BindingFlags.Instance);
			// Определения ламп живут в Signals.Common, а не в Signals.Game,
			// поэтому их типы ищем в отдельной сборке.
			Assembly common = FindAssembly("Signals.Common");
			Type defType = common != null ? common.GetType("Signals.Common.Aspects.AspectBaseDefinition") : null;
			defOnLightsField = defType != null ? defType.GetField("OnLights", BindingFlags.Public | BindingFlags.Instance) : null;
			defBlinkingLightsField = defType != null ? defType.GetField("BlinkingLights", BindingFlags.Public | BindingFlags.Instance) : null;
			defLightSequencesField = defType != null ? defType.GetField("LightSequences", BindingFlags.Public | BindingFlags.Instance) : null;
			Type lightDefType = common != null ? common.GetType("Signals.Common.SignalLightDefinition") : null;
			lightColourField = lightDefType != null ? lightDefType.GetField("Colour", BindingFlags.Public | BindingFlags.Instance) : null;
			Type seqDefType = common != null ? common.GetType("Signals.Common.SignalLightSequenceDefinition") : null;
			sequenceLightsField = seqDefType != null ? seqDefType.GetField("Lights", BindingFlags.Public | BindingFlags.Instance) : null;
			Type managerType = signalsGame.GetType("Signals.Game.SignalManager");
			signalManagerRunningProp = managerType.GetProperty("Running",
				BindingFlags.Public | BindingFlags.Static);
			// Для разовой инвентаризации аспектов (только лог): какие
			// контроллеры и Id вообще есть в мире. Нет полей — нет
			// инвентаризации, на огни это не влияет.
			signalManagerInstanceProp = managerType.GetProperty("Instance",
				BindingFlags.Public | BindingFlags.Static);
			allControllersProp = managerType.GetProperty("AllControllers",
				BindingFlags.Public | BindingFlags.Instance);
		}

		private static Assembly FindAssembly(string name)
		{
			Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
			for (int i = 0; i < loaded.Length; i++)
			{
				if (loaded[i] != null && loaded[i].GetName().Name == name)
				{
					return loaded[i];
				}
			}
			return null;
		}

		private static MethodInfo FindMethod(Type type, string name, int paramCount)
		{
			if (type == null)
				return null;
			MethodInfo[] methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
			for (int i = 0; i < methods.Length; i++)
			{
				if (methods[i].Name == name && methods[i].GetParameters().Length == paramCount)
				{
					return methods[i];
				}
			}
			return null;
		}

		public bool TryGetLampState(TrainCar car, out AlsnTrackState state)
		{
			state = default(AlsnTrackState);
			try
			{
				if (car == null || car.Bogies == null || car.Bogies.Length == 0)
				{
					return false;
				}
				if (!IsRunning())
				{
					state = new AlsnTrackState(AlsnLampCode.White, 0f, 0f, float.MaxValue, true);
					return true;
				}
				// Инвентаризация — до первого успеха: мир сигналов может
				// достроиться позже регистрации провайдера. Внутри троттлинг.
				if (!inventoryLogged)
				{
					LogInventory();
				}

				PerCar per = GetPerCar(car);
				double reverser = ReadReverser(car);
				double speed = car.rb != null ? Vector3.Dot(car.rb.velocity, car.transform.forward) : 0f;
				int directionIntent = per.Direction.Observe(speed, reverser, Time.time);
				bool movingForward = Math.Abs(speed) >= 0.15 ? speed > 0 : directionIntent == 1;

				Bogie bogie = movingForward ? car.FrontBogie : car.RearBogie;
				if (bogie == null || bogie.track == null || bogie.traveller == null || bogie.HasDerailed)
				{
					return false;
				}

			bool alongPositive = bogie.TrackDirectionSign > 0f == movingForward;
			if (TryReadRuCab(car, bogie, alongPositive, out state))
			{
				per.PassedStop = null;
				per.PassedPosKnown = false;
				per.StopApproachTrack = null;
				per.PrevNext = null;
				return true;
			}
			object direction = Enum.ToObject(trackDirectionType, alongPositive ? 0 : 1);

			// Идём до следующего ГЛАВНОГО сигнала, пропуская те, что остались
			// за кормой (проеханные, встречные, чужой маршрут на станции).
			// Без этого первый попавшийся красный сзади давал ложный красный
			// при зелёных впереди. Петля как у М62: ignoreController в 3-м
			// аргументе GetTracksUntilMainSignal.
			object ignoreController = null;
			object info = null;
			// Один массив на все попытки: Invoke не удерживает ссылку,
			// а 16 попыток × 10 Гц × секции — это сотни массивов в секунду.
			object[] args = new object[4];
			for (int attempt = 0; attempt < MaxSkipAttempts; attempt++)
			{
				args[0] = bogie.track;
				args[1] = direction;
				args[2] = ignoreController;
				args[3] = null;
				getTracksMethod.Invoke(null, args);
				info = args[3];
				if (info == null)
				{
					break;
				}
				object foundController = controllerInfoSignalField.GetValue(info);
				if (foundController == null || !GetBool(controllerExistsProp, foundController))
				{
					// Ходок доложил «дальше сигнала нет» — это может
					// быть тупик/петля (info.IsDeadEnd/IsSelfLoop).
					// Раньше info обнулялся, и признак терялся —
					// на тупике прямой и знаковый пути давали
					// разные огни. Оставляем info для флагов,
					// но сигнала впереди нет (next останется null).
					break;
				}
				object foundSignal = null;
				try
				{
					foundSignal = getControllerSignalMethod.Invoke(foundController, null);
				}
				catch
				{
					foundSignal = null;
				}
				if (foundSignal == null || IsSignalAhead(bogie, car, movingForward, alongPositive, foundSignal))
				{
					break;
				}
				ignoreController = foundController;
				info = null;
			}

			object next = null;
			if (info != null)
			{
				object controller = controllerInfoSignalField.GetValue(info);
				if (controller != null && GetBool(controllerExistsProp, controller))
				{
					next = getControllerSignalMethod.Invoke(controller, null);
				}
			}

			if (per.PassedStop != null)
			{
				if (SignalInvalid(per.PassedStop) || !IsStopAspect(per.PassedStop)
					|| IsPassedReleased(car, per, movingForward))
				{
					per.PassedStop = null;
					per.PassedPosKnown = false;
				}
			}
			double bogieSpan = bogie.traveller.Span;
			if (per.PassedStop == null && per.PrevNext != null && ConfirmedPassage(per, bogie.track, bogieSpan, alongPositive))
			{
				per.PassedStop = per.PrevNext;
				per.PassedPos = SignalPosition(per.PrevNext);
				per.PassedPosKnown = true;
			}
			per.PrevNext = next;
			per.StopApproachTrack = null;
			if (next != null && !GetBool(isOffProp, next) && IsStopAspect(next)
				&& TryGetPlacement(next, out var signalTrack, out var signalSpan, out bool signalOut)
				&& signalTrack == bogie.track && signalOut != alongPositive)
			{
				per.StopApproachTrack = signalTrack;
				per.StopApproachBogieSpan = bogieSpan;
				per.StopApproachSignalSpan = signalSpan;
				per.StopApproachOut = alongPositive;
			}

				bool isDeadEnd = info != null && GetBool(controllerInfoDeadEndField, info);
				bool isSelfLoop = info != null && GetBool(controllerInfoSelfLoopField, info);

			// Смена сигнала впереди — в лог с направлением и контекстом
			// движения: без скорости/реверсора/лампы строку «ВСТРЕЧНЫЙ?»
			// не разобрать (секции смотрят в разные стороны).
			if (!ReferenceEquals(next, per.PrevNextLogged))
			{
				per.PrevNextLogged = next;
				if (next != null)
				{
					LogFoundSignal(car, next, info, alongPositive, isDeadEnd, isSelfLoop,
						per.PassedStop != null, reverser, speed);
				}
			}

			int lamp = AlsnLampCode.White;
			string reason = "нет сигнала";
			if (isDeadEnd || isSelfLoop)
			{
				lamp = AlsnLampCode.White;
				reason = isDeadEnd ? "тупик" : "замкнутый маршрут";
			}
			else if (per.PassedStop != null)
			{
				lamp = AlsnLampCode.Red;
				reason = "память проезда запрещающего";
			}
			else if (next != null && !GetBool(isOffProp, next))
			{
				lamp = MapSignal(next);
				reason = "аспект сигнала впереди";
			}
			else if (next != null)
				reason = "сигнал погашен";

			// Посторонний состав впереди — ЖЁЛТО-КРАСНЫЙ, даже при зелёном.
			// По ИСИ занятый блок-участок = красный путевой, а красный
			// путевой в кабине — КЖ до проезда. Красный (К) зажигается
			// только за проезд запрещающего (PassedStop). Раньше здесь
			// стоял К — строже ИСИ, но неверно: машинист видел «стой»
			// там, где настоящий АЛСН показывает «впереди закрыто».
			// Считаем от ТОЙ ЖЕ тележки и в ТУ ЖЕ сторону, что и сигнал:
			// иначе задняя секция смотрела бы назад и ловила вагоны за
			// кормой. Знаковый fallback своё препятствие считает сам
			// (AlsnCore.ApplyObstacleOverride, только для !FromExternal).
			if (lamp != AlsnLampCode.Red && !isDeadEnd && !isSelfLoop
				&& car.trainset != null)
			{
				float obstacle = TrackFollower.GetObstacleDistanceFrom(
					bogie.track, bogie.traveller.Span, alongPositive,
					car.trainset, 400f);
				if (obstacle > 0f && obstacle < 400f)
				{
					lamp = AlsnLampCode.YellowRed;
					reason = "состав впереди";
				}
			}

				float distance = next != null ? DistanceTo(car, next) : float.MaxValue;
				if (TE3Log.Verbose && (lamp != per.LastResolvedLamp
					|| reason != per.LastResolvedReason
					|| !ReferenceEquals(next, per.LastResolvedSignal)
					|| !ReferenceEquals(per.PassedStop, per.LastResolvedPassedStop)))
				{
					per.LastResolvedLamp = lamp;
					per.LastResolvedSignal = next;
					per.LastResolvedPassedStop = per.PassedStop;
					per.LastResolvedReason = reason;
					TE3Log.WriteFile("ALSN-RESOLVE", $"[{car.ID}] огонь={AlsnSystem.LampName(lamp)}"
						+ $" причина={reason} впереди={DescribeResolvedSignal(next)}"
						+ $" память={DescribeResolvedSignal(per.PassedStop)}"
						+ $" дистанция_м={distance:F1} положение_тележки={bogieSpan:F2}"
						+ $" направление={(alongPositive ? "Out" : "In")} скорость={speed:F2} реверсор={reverser:F2}");
				}
				state = new AlsnTrackState(lamp, 0f, 0f, distance, true);
				return true;
			}
			catch (NullReferenceException)
			{
				state = new AlsnTrackState(AlsnLampCode.White, 0f, 0f, float.MaxValue, true);
				return true;
			}
			catch (Exception)
			{
				return false;
			}
		}

		public bool IsRunning()
		{
			try
			{
				return signalManagerRunningProp != null
					&& GetBool(signalManagerRunningProp, null);
			}
			catch (Exception)
			{
				return false;
			}
		}

		// Разовая инвентаризация сигнального мира — только в лог, на огни
		// не влияет. Нужна, потому что Id аспектов задаёт пак сигналов
		// (signal_bundle сжат, из DLL их не достать): единственный способ
		// узнать реальный словарь Id — прочитать его в рантайме.
		// Успехом считается полученный список; до успеха Bridge зовёт
		// повторно (мир сигналов может достроиться позже регистрации).
		private bool inventoryLogged;
		private float lastInventoryTry = -100f;

		// Сводка по миру сигналов: одна строка в лог
		// (как у М62) вместо построчного дампа на все
		// контроллеры. Построчные строки — только в
		// подробном режиме и после назначения
		// аспектов. Если аспектов ещё нет
		// (мир только загрузился) — повтор через 5 с.
		public void LogInventory()
		{
			if (inventoryLogged)
			{
				return;
			}
			// FindObjectOfType сканирует сцену — чаще раза в 5 с не дёргаем.
			if (Time.realtimeSinceStartup - lastInventoryTry < 5f)
			{
				return;
			}
			lastInventoryTry = Time.realtimeSinceStartup;
			try
			{
				object manager = signalManagerInstanceProp != null
					? signalManagerInstanceProp.GetValue(null, null) : null;
				string via = "Instance";
				if (manager == null)
				{
					manager = FindSignalManager();
					via = "FindObjectOfType";
				}
				IList controllers = allControllersProp != null && manager != null
					? allControllersProp.GetValue(manager, null) as IList : null;
				if (controllers == null)
				{
					TE3Log.Write("ALSN", "инвентаризация: недоступна (менеджер="
						+ (manager != null ? via : "нет")
						+ " список=" + (allControllersProp != null ? "поле есть" : "поля нет") + ")");
					return;
				}
				int total = 0;
				int withSignal = 0;
				int dark = 0;
				int withAspects = 0;
				int disallow = 0;
				int shunting = 0;
				int lampGreen = 0;
				int lampYellow = 0;
				int lampRed = 0;
				foreach (object controller in controllers)
				{
					if (controller == null)
					{
						continue;
					}
					total++;
					object signal = null;
					try
					{
						signal = getControllerSignalMethod.Invoke(controller, null);
					}
					catch
					{
					}
					if (signal == null)
					{
						continue;
					}
					withSignal++;
					if (GetBool(isOffProp, signal))
					{
						dark++;
					}
					if (GetBool(isShuntingProp, signal))
					{
						shunting++;
					}
					object aspect = null;
					try
					{
						aspect = currentAspectProp.GetValue(signal, null);
					}
					catch
					{
					}
					if (aspect == null)
					{
						continue;
					}
					withAspects++;
					if (GetBool(aspectDisallowProp, aspect))
					{
						disallow++;
					}
					LampProfile profile = CollectLampProfile(GetDefinition(aspect));
					if (profile.HasGreen)
					{
						lampGreen++;
					}
					if (profile.HasYellow)
					{
						lampYellow++;
					}
					if (profile.HasRed)
					{
						lampRed++;
					}
				}
				TE3Log.Write("ALSN", "инвентаризация (" + via + "): контроллеров=" + total
					+ " с сигналом=" + withSignal
					+ " тёмных=" + dark
					+ " с аспектом=" + withAspects
					+ " запрещающих=" + disallow
					+ " маневр=" + shunting
					+ " лампы З=" + lampGreen + " Ж=" + lampYellow + " К=" + lampRed
					+ " ходок=" + (getTracksMethod != null ? getTracksMethod.Name : "<нет>"));
				if (withAspects > 0)
				{
					inventoryLogged = true;
					if (TE3Log.Verbose)
					{
						int dumped = 0;
						foreach (object controller in controllers)
						{
							if (controller == null)
							{
								continue;
							}
							if (dumped >= 40)
							{
								TE3Log.WriteFile("ALSN", "инвентаризация: ... обрезано на 40");
								break;
							}
							TE3Log.WriteFile("ALSN", DescribeController(controller));
							dumped++;
						}
					}
				}
				else
				{
					TE3Log.WriteFile("ALSN", "инвентаризация: аспекты ещё не назначены — повтор через 5 с");
				}
			}
			catch (Exception ex)
			{
				TE3Log.Write("ALSN", "инвентаризация не удалась: " + ex.GetType().Name);
			}
		}

		// Одна строка описания контроллера для детального дампа.
		private string DescribeController(object controller)
		{
			try
			{
				string type = "?";
				if (controllerTypeField != null)
				{
					object t = controllerTypeField.GetValue(controller);
					if (t != null)
					{
						type = t.ToString();
					}
				}
				object signal = null;
				try
				{
					signal = getControllerSignalMethod.Invoke(controller, null);
				}
				catch
				{
				}
				if (signal == null)
				{
					return "сигнал: тип=" + type + " главного сигнала нет";
				}
				string desc;
				object aspect = null;
				try
				{
					aspect = currentAspectProp.GetValue(signal, null);
				}
				catch
				{
				}
				string id = aspect != null ? aspectIdProp.GetValue(aspect, null) as string : null;
				bool disallow = aspect != null && GetBool(aspectDisallowProp, aspect);
				bool off = GetBool(isOffProp, signal);
				bool shunting = GetBool(isShuntingProp, signal);
				LampProfile profile = aspect != null
					? CollectLampProfile(GetDefinition(aspect)) : default(LampProfile);
				desc = "тип=" + type
					+ " выкл=" + (off ? 1 : 0)
					+ " маневр=" + (shunting ? 1 : 0)
					+ " Id=" + (id ?? "<нет>")
					+ " запрет=" + (disallow ? 1 : 0)
					+ " лампы=" + (profile.HasGreen ? "З" : "-")
						+ (profile.HasYellow ? "Ж" : "-") + (profile.HasRed ? "К" : "-");
				return desc;
			}
			catch (Exception ex)
			{
				return "сигнал: описание не удалось: " + ex.GetType().Name;
			}
		}

		// Менеджер сигналов мимо синглтона: поиск объекта в сцене по типу.
		// Нужен инвентаризации, когда свойство Instance недоступно.
		private static object FindSignalManager()
		{
			try
			{
				Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
				for (int i = 0; i < loaded.Length; i++)
				{
					if (loaded[i] == null || loaded[i].GetName().Name != "Signals.Game")
					{
						continue;
					}
					Type managerType = loaded[i].GetType("Signals.Game.SignalManager");
					if (managerType == null)
					{
						return null;
					}
					MethodInfo find = typeof(UnityEngine.Object).GetMethod("FindObjectOfType",
						new Type[] { typeof(Type) });
					if (find == null)
					{
						return null;
					}
					return find.Invoke(null, new object[] { managerType });
				}
			}
			catch
			{
			}
			return null;
		}

		// Смена сигнала впереди — в лог с направлением. Направление
		// контроллера (Out/In) против нашего хода = кандидат во
		// встречные; пока только наблюдаем (фильтр — геометрия), решение
		// о встречности примем по этим строкам.
		private void LogFoundSignal(TrainCar car, object signal, object info, bool alongPositive,
			bool isDeadEnd, bool isSelfLoop, bool passedStop, double reverser, double speed)
		{
			try
			{
				string type = "?";
				int signalDir = -1;
				if (info != null)
				{
					try
					{
						object controller = controllerInfoSignalField.GetValue(info);
						if (controller != null && controllerTypeField != null)
						{
							object t = controllerTypeField.GetValue(controller);
							if (t != null)
							{
								type = t.ToString();
							}
						}
					}
					catch
					{
					}
					try
					{
						if (controllerInfoSignalDirectionField != null)
						{
							signalDir = Convert.ToInt32(
								controllerInfoSignalDirectionField.GetValue(info));
						}
					}
					catch
					{
					}
				}
				object aspect = currentAspectProp.GetValue(signal, null);
				string id = aspect != null ? aspectIdProp.GetValue(aspect, null) as string : null;
				bool disallow = aspect != null && GetBool(aspectDisallowProp, aspect);
				bool off = GetBool(isOffProp, signal);
				int ours = alongPositive ? 0 : 1;
				float dist = DistanceTo(car, signal);
				string rawLamp;
				if (isDeadEnd || isSelfLoop)
				{
					rawLamp = AlsnSystem.LampName(AlsnLampCode.White) + "(тупик)";
				}
				else if (passedStop)
				{
					rawLamp = AlsnSystem.LampName(AlsnLampCode.Red) + "(проехан)";
				}
				else if (off)
				{
					rawLamp = AlsnSystem.LampName(AlsnLampCode.White) + "(погашен)";
				}
				else
				{
					rawLamp = AlsnSystem.LampName(MapSignal(signal));
				}
				TE3Log.Write("ALSN", "сигнал впереди: секция=" + Te3Sections.Name(car)
					+ " v=" + speed.ToString("F1") + " рев=" + reverser.ToString("F2")
					+ " тип=" + type
					+ " Id=" + (id ?? "<погашен>")
					+ " запрет=" + (disallow ? 1 : 0)
					+ " напр.сигнала=" + (signalDir == 0 ? "Out" : signalDir == 1 ? "In" : "?")
					+ " наш ход=" + (alongPositive ? "Out" : "In")
					+ (signalDir >= 0 && signalDir != ours ? " ВСТРЕЧНЫЙ?" : "")
					+ " дист=" + (dist < float.MaxValue ? dist.ToString("F0") + "м" : "?")
					+ " даст=" + rawLamp);
			}
			catch
			{
			}
		}

		private static bool GetBool(PropertyInfo prop, object obj)
		{
			if (prop == null)
			{
				return false;
			}
			object value = prop.GetValue(obj, null);
			return value is bool b && b;
		}

		private static bool GetBool(FieldInfo field, object obj)
		{
			if (field == null || obj == null)
			{
				return false;
			}
			object value = field.GetValue(obj);
			return value is bool b && b;
		}

		private PerCar GetPerCar(TrainCar car)
		{
			// Раньше чистка шла только при добавлении нового вагона: на
			// длинной сессии без спавна мёртвые записи копились. Теперь —
			// ещё и по времени (троттлинг 30 с, проход только по ключам).
			if (Time.realtimeSinceStartup - lastPruneTime >= 30f)
			{
				lastPruneTime = Time.realtimeSinceStartup;
				Prune();
			}
			if (cars.TryGetValue(car, out PerCar per))
			{
				return per;
			}
			per = new PerCar();
			cars[car] = per;
			return per;
		}

		private void Prune()
		{
			List<TrainCar> dead = null;
			foreach (KeyValuePair<TrainCar, PerCar> pair in cars)
			{
				if (pair.Key == null)
				{
					if (dead == null)
					{
						dead = new List<TrainCar>();
					}
					dead.Add(pair.Key);
				}
			}
			if (dead != null)
			{
				for (int i = 0; i < dead.Count; i++)
				{
					cars.Remove(dead[i]);
				}
			}
		}

		private static double ReadReverser(TrainCar car)
		{
			if (SimPortReader.TryGet(car, "reverser.CONTROL_EXT_IN", out FastPort port))
			{
				return port.Get();
			}
			return 0.5;
		}

	private bool SignalInvalid(object signal)
	{
		if (signal == null)
		{
			return true;
		}
		try
		{
			return signalDefinitionProp == null
				|| signalDefinitionProp.GetValue(signal, null) == null;
		}
		catch
		{
			return true;
		}
	}

	// Проеханный запрещающий отпускаем, когда он остался далеко за кормой:
	// занятый нами блок красным и останется, ждать его "разрешения"
	// бессмысленно — красный бы залипал навсегда при зелёных впереди.
	private bool IsPassedReleased(TrainCar car, PerCar per, bool movingForward)
	{
		if (per == null || per.PassedStop == null || !per.PassedPosKnown || car == null)
		{
			return false;
		}
		float behind = Vector3.Distance(car.transform.position, per.PassedPos);
		if (behind <= PassedReleaseM)
		{
			return false;
		}
		// Далеко — отпускаем только если сигнал действительно сзади, а не
		// впереди по кривой (дистанция-то по прямой).
		Vector3 trainForward = movingForward
			? car.transform.forward : -car.transform.forward;
		Vector3 toSignal = per.PassedPos - car.transform.position;
		trainForward.y = 0f;
		toSignal.y = 0f;
		if (trainForward.sqrMagnitude < 0.0001f || toSignal.sqrMagnitude < 0.0001f)
		{
			return false;
		}
		return Vector3.Dot(trainForward.normalized, toSignal.normalized) <= AheadDotThreshold;
	}

	// Сигнал впереди поезда? Проверка геометрией от тележки (как у М62):
	// ходок сигналов может вернуть светофор за кормой или на чужой маршрут.
	private bool IsSignalAhead(Bogie bogie, TrainCar car, bool movingForward, bool alongPositive, object signal)
	{
		if (signal == null || bogie == null || car == null || signalDefinitionProp == null)
		{
			return true;
		}
		if (TryGetPlacement(signal, out var track, out double span, out bool signalOut))
		{
			// Направление размещения задаёт, куда смотрит светофор.
			// Если он на другом пути, направление уже выбрал TrackWalker
			// с учётом того, каким концом соединены участки.
			return track != bogie.track || (signalOut != alongPositive
				&& (span - bogie.traveller.Span) * (alongPositive ? 1 : -1) >= 0);
		}
		object definition;
		try
		{
			definition = signalDefinitionProp.GetValue(signal, null);
		}
		catch
		{
			return true;
		}
		Component component = definition as Component;
		if (component == null)
		{
			return true;
		}
		Vector3 trainForward = movingForward ? car.transform.forward : -car.transform.forward;
		Vector3 toSignal = component.transform.position - bogie.transform.position;
		trainForward.y = 0f;
		toSignal.y = 0f;
		if (trainForward.sqrMagnitude < 0.0001f || toSignal.sqrMagnitude < 0.0001f)
		{
			return true;
		}
		return Vector3.Dot(trainForward.normalized, toSignal.normalized) > AheadDotThreshold;
	}

	private bool TryGetPlacement(object signal, out RailTrack track, out double span, out bool signalOut)
	{
		track = null;
		span = 0;
		signalOut = false;
		object controller = signalControllerProp?.GetValue(signal, null);
		object placement = controller == null ? null : signalPlacementProp?.GetValue(controller, null);
		if (placement == null || !(placementTrackField?.GetValue(placement) is RailTrack placedTrack)
			|| !(placementSpanField?.GetValue(placement) is double placedSpan)
			|| placementDirectionField == null)
			return false;

		track = placedTrack;
		span = placedSpan;
		signalOut = Convert.ToInt32(placementDirectionField.GetValue(placement)) == 0;
		return true;
	}

	private static bool ConfirmedPassage(PerCar per, RailTrack track, double span, bool alongPositive)
	{
		RailTrack approachTrack = per.StopApproachTrack;
		int step = per.StopApproachOut ? 1 : -1;
		if (approachTrack == null || !((per.StopApproachSignalSpan - per.StopApproachBogieSpan) * step >= 0))
			return false;

		if (approachTrack == track)
			return per.StopApproachOut == alongPositive && (span - per.StopApproachSignalSpan) * step > 0;

		var branch = per.StopApproachOut ? approachTrack.GetOutBranch() : approachTrack.GetInBranch();
		return branch != null && branch.track == track && branch.first == alongPositive;
	}

	private bool TryReadRuCab(TrainCar car, Bogie bogie, bool alongPositive, out AlsnTrackState state)
	{
		state = default;
		if (ruCabRead == null || ruCabActive == null)
			return false;

		try
		{
			if (!ruCabActive())
				return false;
			object[] args = { car, bogie.track, bogie.traveller.Span, alongPositive ? 1 : -1, false, null, true };
			object code = ruCabRead.Invoke(null, args);
			int lamp;
			switch (code?.ToString())
			{
				case "Green": lamp = AlsnLampCode.Green; break;
				case "Yellow": lamp = AlsnLampCode.Yellow; break;
				case "YellowRed": lamp = AlsnLampCode.YellowRed; break;
				case "Red": lamp = AlsnLampCode.Red; break;
				case "White":
				case "Unknown": lamp = AlsnLampCode.White; break;
				default: return false;
			}
			float distance = args[5] != null ? DistanceTo(car, args[5]) : float.MaxValue;
			state = new AlsnTrackState(lamp, 0f, 0f, distance, true);
			if (!ruCabReadLogged)
			{
				ruCabReadLogged = true;
				TE3Log.Write("ALSN", "показания кабины читаются через RuSignals.CabRoute.Read");
			}
			return true;
		}
		catch (Exception ex)
		{
			if (!ruCabReadFailedLogged)
			{
				ruCabReadFailedLogged = true;
				TE3Log.Write("ALSN", "RuSignals.CabRoute.Read недоступен: " + ex.GetBaseException().Message);
			}
			return false;
		}
	}

	private Vector3 SignalPosition(object signal)
	{
		try
		{
			if (signalDefinitionProp != null)
			{
				Component component =
					signalDefinitionProp.GetValue(signal, null) as Component;
				if (component != null)
				{
					return component.transform.position;
				}
			}
		}
		catch
		{
		}
		return Vector3.zero;
	}

		private float DistanceTo(TrainCar car, object signal)
		{
			object definition = signalDefinitionProp != null
				? signalDefinitionProp.GetValue(signal, null)
				: null;
			Component component = definition as Component;
			if (component == null)
			{
				return float.MaxValue;
			}
			return Vector3.Distance(car.transform.position, component.transform.position);
		}

	// ----- Огни светофора -> код АЛСН -----
	//
	// Семантика по ИСИ РЖД:
	//   запрещающий ВПЕРЕДИ (проезд ещё только предстоит) — ЖЁЛТО-КРАСНЫЙ
	//     ("впереди закрыто, готовься остановиться");
	//   запрещающий ПРОЕХАН (PassedStop) — КРАСНЫЙ;
	//   препятствие (занятый блок) — ЖЁЛТО-КРАСНЫЙ, как красный путевой.
	// Поэтому MapSignal никогда не возвращает Red: красный ставит только
	// память проеханного. Раньше подход к красному сразу зажигал К — отсюда и "красный при зелёных" в кабине, когда следующий
	// за красным сигнал уже зелёный, а также неверный огонь подхода.
	private string DescribeResolvedSignal(object signal)
	{
		if (signal == null)
			return "-";
		try
		{
			object aspect = currentAspectProp.GetValue(signal, null);
			var definition = signalDefinitionProp?.GetValue(signal, null) as Component;
			string identity = definition != null
				? $"{definition.name}#{definition.GetInstanceID()}"
				: System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(signal).ToString();
			string aspectId = aspect == null ? "-" : aspectIdProp.GetValue(aspect, null) as string;
			return $"{identity}/{aspectId} запрет={(aspect != null && GetBool(aspectDisallowProp, aspect) ? 1 : 0)}";
		}
		catch (Exception ex)
		{
			return $"недоступно({ex.GetType().Name})";
		}
	}

	private int MapSignal(object signal)
	{
		if (signal == null || GetBool(isShuntingProp, signal))
		{
			return AlsnLampCode.White;
		}
		object aspect = currentAspectProp.GetValue(signal, null);
		if (aspect == null)
		{
			return AlsnLampCode.White;
		}
		bool disallow = GetBool(aspectDisallowProp, aspect);
		string id = aspectIdProp.GetValue(aspect, null) as string;
		// Пригласительный/разрешённый вход: проезд разрешён, в кабине КЖ.
		if (id == "RESTRICTED_ENTRY" || id == "INVITATION")
		{
			return AlsnLampCode.YellowRed;
		}
		if (disallow)
		{
			return AlsnLampCode.YellowRed;
		}
		switch (id)
		{
			// --- DVSignals ---
			case "CLEAR":
				return AlsnLampCode.Green;
			case "NEXT_STOP":
				return AlsnLampCode.Yellow;
			case "NEXT_RESTRICTED":
				return AlsnLampCode.Green;
			case "RESTRICTED":
			case "RESTRICTED_NEXT_STOP":
			case "RESTRICTED_NEXT_RESTRICTED":
				return AlsnLampCode.Yellow;
			// --- RTS.Signals (см. SIGNALLING_RU.md мода) ---
			case "OPEN":
				return AlsnLampCode.Green;
			case "CAUTION":
			case "CAUTION_FLASHING":
			case "DIVERGING_CAUTION":
			case "DIVERGING_OPEN":
				// Два жёлтых / жёлто-зелёные сочетания: в АЛСН
				// комбинированного огня нет — жёлтый.
				return AlsnLampCode.Yellow;
			case "STOP":
				return AlsnLampCode.YellowRed;
			case "SHUNTING_OPEN":
			case "DARK":
				return AlsnLampCode.White;
			default:
				break;
		}
		LampProfile profile = CollectLampProfile(GetDefinition(aspect));
		if (profile.HasRed)
		{
			// Красная лампа впереди — КЖ (подход), не К.
			return AlsnLampCode.YellowRed;
		}
		if (profile.HasGreen)
		{
			return profile.HasYellow ? AlsnLampCode.Yellow : AlsnLampCode.Green;
		}
		if (profile.HasYellow)
		{
			return AlsnLampCode.Yellow;
		}
		return AlsnLampCode.White;
	}

	// "Стоп" для памяти красного: запрещающий, проезд которого запрещён.
	// Пригласительный/вход с резервом (RESTRICTED_ENTRY/INVITATION) проезд
	// разрешают — память красного не взводим. Маневровые — белые всегда.
	private bool IsStopAspect(object signal)
	{
		if (signal == null || GetBool(isShuntingProp, signal))
		{
			return false;
		}
		object aspect = currentAspectProp.GetValue(signal, null);
		if (aspect == null)
		{
			return false;
		}
		string id = aspectIdProp.GetValue(aspect, null) as string;
		if (id == "RESTRICTED_ENTRY" || id == "INVITATION")
		{
			return false;
		}
		if (id == "STOP")
		{
			return true;
		}
		if (GetBool(aspectDisallowProp, aspect))
		{
			return true;
		}
		LampProfile profile = CollectLampProfile(GetDefinition(aspect));
		return profile.HasRed && !profile.HasYellow;
	}

		private object GetDefinition(object aspect)
		{
			return aspectGetDefinitionMethod != null ? aspectGetDefinitionMethod.Invoke(aspect, null) : null;
		}

		private LampProfile CollectLampProfile(object definition)
		{
			LampProfile profile = default(LampProfile);
			if (definition == null)
			{
				return profile;
			}
			CollectLampArray(defOnLightsField != null ? defOnLightsField.GetValue(definition) as Array : null, ref profile);
			CollectLampArray(defBlinkingLightsField != null ? defBlinkingLightsField.GetValue(definition) as Array : null, ref profile);
			Array sequences = defLightSequencesField != null ? defLightSequencesField.GetValue(definition) as Array : null;
			if (sequences != null)
			{
				for (int i = 0; i < sequences.Length; i++)
				{
					object sequence = sequences.GetValue(i);
					if (sequence != null)
					{
						CollectLampArray(sequenceLightsField != null ? sequenceLightsField.GetValue(sequence) as Array : null, ref profile);
					}
				}
			}
			return profile;
		}

		private void CollectLampArray(Array lights, ref LampProfile profile)
		{
			if (lights == null || lightColourField == null)
			{
				return;
			}
			for (int i = 0; i < lights.Length; i++)
			{
				object light = lights.GetValue(i);
				if (light == null)
				{
					continue;
				}
				object colour = lightColourField.GetValue(light);
				if (colour is Color c)
				{
					ClassifyColor(c, ref profile);
				}
			}
		}

		private static void ClassifyColor(Color color, ref LampProfile profile)
		{
			float r = color.r;
			float g = color.g;
			float b = color.b;
			// Порядок обязательный: жёлтый почти белый, а зелёный от
			// белого отличается только долей красного.
			if (r > 0.75f && g > 0.75f && b > 0.75f)
			{
				return;
			}
			if (g > 0.4f && r > 0.4f && g >= b)
			{
				profile.HasYellow = true;
			}
			else if (g > 0.35f && g >= r && g >= b)
			{
				profile.HasGreen = true;
			}
			else if (r > 0.35f && r >= g && r >= b)
			{
				profile.HasRed = true;
			}
		}
	}
}
