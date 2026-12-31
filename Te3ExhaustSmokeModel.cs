using UnityEngine;

namespace TE3Logic
{
	// Математика дыма ТЭ-3: цвет/альфа по lambda (богатость), heat, rpm, нагрузке.
	//
	// База — модель М62 один в один (калибровка «густой чёрный клубами на
	// наборе, сажа в гору под нагрузкой»), плюс улучшения из TurboTurbo:
	//   - сглаживание сажи с разными тау нарастания/спада (0,08/0,4 с) —
	//     убирает дрожание и даёт атаку как у турбоямы, а не ступеньку;
	//   - порог и степень по мощности (SootPowerFloor/Exponent) — на
	//     холодном дизеле сажи нет даже при богатой смеси;
	//   - чистая альфа от heat (CleanMin/MaxHeatAlpha), а не от lambda.
	// Своё, м62шное, оставлено: подсолка по нагрузке (LoadSaltAlpha),
	// лямбда сажи 1,15/0,82, wet-stack 0,16/0,26, масляный оттенок 0,08.
	public sealed class Te3ExhaustSmokeModel
	{
		public const float CleanExhaustLambdaReference = 1.6f;

		public static readonly Color ColorIdleHaze = new Color(0.62f, 0.59f, 0.47f, 1f);
		public static readonly Color ColorCleanBurn = new Color(0.45f, 0.45f, 0.45f, 1f);
		public static readonly Color ColorHeavySoot = new Color(0.05f, 0.05f, 0.05f, 1f);
		public static readonly Color ColorWetStack = new Color(0.93f, 0.93f, 0.93f, 1f);
		public static readonly Color ColorOilBurn = new Color(0.44f, 0.52f, 0.85f, 1f);

		public float CleanExhaustLambda = 1.6f;
		// Чистая альфа от прогрева (TurboTurbo): на холодную почти
		// невидимка, на горячую — рабочий дымок.
		public float CleanMinHeatAlpha = 0.002f;
		public float CleanMaxHeatAlpha = 0.08f;
		public float CleanBurnHeat = 0.22f;

		public float SootOnsetLambda = 1.15f;
		public float SootOpaqueLambda = 0.82f;
		public float SootCurveExponent = 1.35f;
		// Разные тау (TurboTurbo): сажа вскакивает быстро (турбояма),
		// а сходит медленно (догорание).
		public float SootIncreaseTau = 0.08f;
		public float SootDecreaseTau = 0.4f;
		public float SootMaxAlpha = 0.95f;
		// Сажа от мощности (TurboTurbo): множитель heat^exp с полом —
		// на малых газах сажи нет, даже если смесь богатая.
		public float SootPowerFloor = 0.1f;
		public float SootPowerExponent = 1f;

		public float WetStackFillHeat = 0.16f;
		public float WetStackReleaseHeat = 0.26f;
		public float WetStackFillRate = 0.012f;
		public float WetStackReleaseRate = 0.5f;
		public float WetStackMistStrength = 4f;
		public float WetStackMaxAlpha = 0.95f;

		public float OilTintStrength = 0.08f;
		public float OilRpmExponent = 2.5f;

		public float LoadSaltAlpha = 0.22f;

		private float wetStackAccumulator;
		private float soot;

		public Color Color { get; private set; }

		public float SootAlpha { get; private set; }

		public float WetAlpha { get; private set; }

		// Масса частиц для кодирования плотности в альфу (TurboTurbo):
		// шейдер дыма читает плотность из альфы частицы.
		public const float Density = 150f;

		public float ParticulateMass { get; private set; }

		public float MaxParticulateMass
		{
			get { return Density * (CleanMaxHeatAlpha + WetStackMaxAlpha + SootMaxAlpha); }
		}

		public void FillWetStack()
		{
			wetStackAccumulator = 1f;
		}

		public void Update(float lambda, float rpmNorm, float heat, float loadNorm, bool engineOn, float delta)
		{
			if (!engineOn)
			{
				soot = 0f;
				Color = Color.clear;
				SootAlpha = 0f;
				WetAlpha = 0f;
				ParticulateMass = 0f;
				return;
			}
			rpmNorm = Mathf.Clamp01(rpmNorm);
			heat = Mathf.Clamp01(heat);
			loadNorm = Mathf.Clamp01(loadNorm);

			float cleanT = Mathf.InverseLerp(0f, CleanBurnHeat, heat);
			Color finalColor = Color.Lerp(ColorIdleHaze, ColorCleanBurn, cleanT);
			finalColor = Color.Lerp(finalColor, ColorHeavySoot, LoadSaltAlpha * loadNorm);

			float cleanAlpha = Mathf.Lerp(CleanMinHeatAlpha, CleanMaxHeatAlpha, heat);

			float oilTint = Mathf.Clamp01(OilTintStrength * Mathf.Pow(rpmNorm, OilRpmExponent));
			finalColor = Color.Lerp(finalColor, ColorOilBurn, oilTint);

			float sootTarget = Mathf.InverseLerp(SootOnsetLambda, SootOpaqueLambda, lambda);
			sootTarget = Mathf.Pow(sootTarget, SootCurveExponent);
			// Экспоненциальное сглаживание с разными тау (TurboTurbo).
			float tau = sootTarget > soot ? SootIncreaseTau : SootDecreaseTau;
			soot += (sootTarget - soot) * (1f - Mathf.Exp(-delta / tau));
			float powerGate = Mathf.Lerp(SootPowerFloor, 1f, Mathf.Pow(heat, SootPowerExponent));
			float sootAlpha = SootMaxAlpha * soot * powerGate;
			sootAlpha = Mathf.Max(sootAlpha, LoadSaltAlpha * loadNorm);

			float wetAlpha = 0f;
			if (heat < WetStackFillHeat)
			{
				float fillT = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0f, WetStackFillHeat, heat));
				wetStackAccumulator = Mathf.Min(1f, wetStackAccumulator + WetStackFillRate * fillT * delta);
			}
			else if (heat > WetStackReleaseHeat)
			{
				float releaseT = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(WetStackReleaseHeat, 1f, heat));
				wetAlpha = Mathf.Clamp01(WetStackReleaseRate * wetStackAccumulator * releaseT * WetStackMistStrength);
				wetStackAccumulator = Mathf.Max(0f, wetStackAccumulator - WetStackReleaseRate * releaseT * delta);
			}

			float totalAlpha = cleanAlpha + wetAlpha + sootAlpha;
			Color color = (finalColor * cleanAlpha + ColorWetStack * wetAlpha + ColorHeavySoot * sootAlpha) / totalAlpha;
			color.a = 1f - (1f - cleanAlpha) * (1f - wetAlpha) * (1f - sootAlpha);
			Color = color;
			SootAlpha = sootAlpha;
			WetAlpha = wetAlpha;
			ParticulateMass = Density * totalAlpha;
		}
	}

	public static class Te3ExhaustVelocity
	{
		// Холостой ход чуть выше м62шного (TurboTurbo: 2) — столб 2Д100
		// повыше, труба длиннее.
		public static float Idle = 2f;
		public static float FullLoad = 15f;

		public static float Calculate(float heat)
		{
			return Mathf.Lerp(Idle, FullLoad, Mathf.Clamp01(heat));
		}
	}
}
