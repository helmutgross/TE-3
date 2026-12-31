using UnityEngine;

namespace TE3Logic
{
	// Периодически согласует съёмные рукоятки всех ТЭ-3 с авторитетным
	// режимом хоста. Отдельный постоянный компонент, потому что настройки
	// приходят по сети уже после спавна вагонов, а сами вагоны появляются
	// и исчезают по ходу сессии. В одиночной игре ничего не делает.
	public class Te3HandlePresence : MonoBehaviour
	{
		private const float Interval = 2f;

		private float next;

		private void Update()
		{
			if (!Te3Net.MultiplayerActive)
			{
				return;
			}
			if (Time.unscaledTime < next)
			{
				return;
			}
			next = Time.unscaledTime + Interval;
			DetachableHandle.SyncPresence();
		}
	}
}
