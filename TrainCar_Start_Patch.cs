using HarmonyLib;
using DV;
using DV.CashRegister;

namespace TE3Logic
{
	// Вешаем кран 395 на тепловоз ТЭ-3 сразу после TrainCar.Start.
	[HarmonyPatch(typeof(TrainCar), "Start")]
	public static class TrainCar_Start_Patch
	{
		public static void Postfix(TrainCar __instance)
		{
			if (!TE3PatchCache.IsTE3Name(__instance.gameObject.name))
			{
				return;
			}
			TE3Logic.Main.BootLog("TrainCar.Start: " + __instance.gameObject.name);
			TE3Logic.Main.Log("[TE3] TrainCar.Start: " + __instance.gameObject.name);
			// Регистрируем секцию до всех остальных компонентов, чтобы они
			// могли сразу спросить, есть ли вторая секция тепловоза.
			// ТЭ-3 двухсекционный: вторая секция — это отдельный вагон,
			// связанный с первым MU-кабелем. Подробности в Te3Sections.
			Te3Sections.Register(__instance);
			TE3HandleHintBoard.EnsureUpdater();
			TE3Log.Write("SECT", "секция зарегистрирована: "
				+ Te3Sections.Describe(__instance)
				+ " | ведущая=" + Te3Sections.IsLeadingSection(__instance));
			if (__instance.GetComponent<TE3_395_Behavior>() == null)
			{
				__instance.gameObject.AddComponent<TE3_395_Behavior>();
				TE3Logic.Main.Log("[TE3] [395] Кран 395 прикреплён.");
			}
			// Своя тяга: паспортная кривая, 16 позиций и настоящие ступени
			// ослабления поля. Отдельный компонент, а не часть крана 395:
			// момент пишется из TickEvent симуляции, и крану 395 тяга не
			// нужна — он ей только пользуется для приборов.
			TractionOverride.Attach(__instance);
			// Лампы АЛСН живут отдельным компонентом: свой порт-обмен
			// и своя логика, чтобы не мешать крану 395.
			if (__instance.GetComponent<AlsnSystem>() == null)
			{
				__instance.gameObject.AddComponent<AlsnSystem>();
				TE3Logic.Main.Log("[TE3] [ALSN] Лампы АЛСН прикреплены.");
			}
			// Лампы щитка: сброс нагрузки секций (ZN1/ZN2) и работа дизеля
			// соседней секции (Diz2). Своя логика и свои порты.
			if (__instance.GetComponent<Te3LoadLampSystem>() == null)
			{
				__instance.gameObject.AddComponent<Te3LoadLampSystem>();
				TE3Logic.Main.Log("[TE3] [ЛАМПЫ] Лампы щитка прикреплены.");
			}
			// Подсветка шкал приборов: отдельный компонент, потому что
			// материал лежит в бандле кабины и правится только в рантайме.
			if (__instance.GetComponent<InstrumentBacklight>() == null)
			{
				__instance.gameObject.AddComponent<InstrumentBacklight>();
				TE3Logic.Main.Log("[TE3] [PRIB] Подсветка приборов прикреплена.");
			}
			// Гейт звука работы: держит слои de.RPM_NORMALIZED молчащими,
			// пока играет клип запуска.
			TE3EngineSoundGate.Attach(__instance);
			TE3Logic.Main.Log("[TE3] [AUDIO] Гейт звука работы прикреплён.");
			// Разведка холодильника и переходов: лог портов авт.регулирования,
			// жалюз, муфты и «управления переходом» плюс геометрия мешей
			// жалюзи (za/zz/z). Ничего не пишет и не двигает — только данные
			// для построения логики.
			if (__instance.GetComponent<Te3CoolingProbe>() == null)
			{
				__instance.gameObject.AddComponent<Te3CoolingProbe>();
				TE3Logic.Main.Log("[TE3] [ХОЛОД] Разведка охлаждения прикреплена.");
			}
			// Визуальный тест жалюзи: порты ZhVerh/ZhLeft/ZhRight крутят
			// створки на угол вокруг своей оси с фиксацией петли.
			if (__instance.GetComponent<Te3Louvers>() == null)
			{
				__instance.gameObject.AddComponent<Te3Louvers>();
				TE3Logic.Main.Log("[TE3] [ЖАЛУЗИ] Тест открывания прикреплён.");
			}
			// Съёмные рукоятки: реверсора и отсечки тормоза. Меш кабины
			// переносится между гнездом и камерой, порт рычага удерживается
			// в безопасном значении, пока рукоятка снята.
			// Наличие рукояток определяет авторитетный режим (хост в
			// мультиплеере, локальная настройка в одиночной игре); в сети
			// настройки могут прийти позже — недостающие рукоятки доставит
			// Te3HandlePresence.
			// Проверяем наличие по ТИПУ рукоятки: раньше проверка была слепой к kind
			// (GetComponent ==null / GetComponents.Length < 2), и при опредённом
			// порядке настроек один тип не создавался вообще.
			if (Te3Net.WantsHandle(DetachableHandle.Kind.Reverser)
				&& DetachableHandle.Find(__instance, DetachableHandle.Kind.Reverser) == null)
			{
				DetachableHandle.Create(__instance, DetachableHandle.Kind.Reverser);
				TE3Logic.Main.Log("[TE3] [РУЧ] Съёмная рукоятка реверсора прикреплена.");
			}
			if (Te3Net.WantsHandle(DetachableHandle.Kind.BrakeCutout)
				&& DetachableHandle.Find(__instance, DetachableHandle.Kind.BrakeCutout) == null)
			{
				DetachableHandle.Create(__instance, DetachableHandle.Kind.BrakeCutout);
				TE3Logic.Main.Log("[TE3] [ОТСЕЧКА] Съёмная рукоятка отсечки прикреплена.");
			}
			// Вал реверсора Cont_Rev: три положения по Z плюс щелчок
			// reverser.wav в момент перестановки рукоятки (звук локальный,
			// дальше 3 м не слышно).
			Te3ReverserShaft.Attach(__instance);
			TE3Logic.Main.Log("[TE3] [РЕВЕРСОР] Вал реверсора прикреплён.");
			// Поездные контакторы П1-П3: замыкают схему ТЭД на 1-й позиции,
			// с рассинхроном, дугой на поинтах и лязгом (вариант А: спрайт+свет).
			Te3TractionContactors.Attach(__instance);
			TE3Logic.Main.Log("[TE3] [КОНТАКТОРЫ] Поездные контакторы прикреплены.");
			// Часы на скоростемере: механические, заводятся взводом
			// (Clock.EXT_IN) и показывают игровое время. Свой компонент —
			// свой поиск стрелок и свой цикл жизни кабины.
			Te3Clock.Attach(__instance);
			TE3Logic.Main.Log("[TE3] [ЧАСЫ] Часы скоростемера прикреплены.");
			// Ограничитель скорости ТЭ-3 (100 км/ч): применяет тормозной
			// момент к колёсам, чтобы скорость не превышала паспортный предел.
			Te3SpeedLimiter.Attach(__instance);
			TE3Logic.Main.Log("[TE3] [ЛИМИТЕР] Ограничитель скорости прикреплён.");
			// Видимые лучи прожектора и буферных огней (VLB-конусы кодом:
			// разворот строится явно наружу+вниз, вкл — за тумблерными
			// портами, яркость — за погодой).
			Te3HeadlightBeams.Attach(__instance);
		}
	}
}
