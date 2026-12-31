using System;
using System.Reflection;

namespace TE3Logic
{
	// Обёртка над портом SimulationFlow: убирает рефлексию с горячего пути
	// (порты читаются каждый FixedUpdate) за счёт заранее связанных делегатов.
	public class FastPort
	{
		private object target;
		private PropertyInfo prop;
		private Func<float> getter;
		private Action<float> setter;
		private string kind = "?";
		private string valueKind = "?";
		private string portId = "?";

		// Порты приходят вперемешку с предохранителями (Fuse), у которых
		// метода ExternalValueUpdate нет, поэтому принимаем его «мягко».
		public FastPort(object tgt, PropertyInfo p)
		{
			target = tgt;
			prop = p;
			ReadKind();
			BuildFastAccessors();
		}

		// Имя порта. Нужно для отчёта: без него в логе видно только значения,
		// а перебор валов мотор-комплекта идёт как раз по именам.
		public string PortId
		{
			get { return portId; }
		}

		public object Target
		{
			get { return target; }
		}

		// Тип порта (IN / OUT / EXTERNAL_IN / ...) — по нему видно, что
		// порт вообще можно кормить снаружи.
		public string Kind
		{
			get { return kind; }
		}

		public string ValueKind
		{
			get { return valueKind; }
		}

		public bool CanWrite
		{
			get { return setter != null || (prop != null && prop.CanWrite); }
		}

		private void ReadKind()
		{
			if (target == null)
			{
				return;
			}
			try
			{
				Type type = target.GetType();
				FieldInfo idField = type.GetField("id", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
				if (idField != null && idField.FieldType == typeof(string))
				{
					string id = idField.GetValue(target) as string;
					if (!string.IsNullOrEmpty(id))
					{
						portId = id;
					}
				}
				FieldInfo typeField = type.GetField("type", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
				if (typeField != null && typeField.FieldType.IsEnum)
				{
					object value = typeField.GetValue(target);
					kind = Enum.GetName(typeField.FieldType, value) ?? Convert.ToInt32(value).ToString();
				}
				FieldInfo valueField = type.GetField("valueType", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
				if (valueField != null && valueField.FieldType.IsEnum)
				{
					object value = valueField.GetValue(target);
					valueKind = Enum.GetName(valueField.FieldType, value) ?? Convert.ToInt32(value).ToString();
				}
			}
			catch
			{
				kind = kind + "?";
			}
		}

		private void BuildFastAccessors()
		{
			try
			{
				if (target != null && prop != null && prop.CanRead && prop.PropertyType == typeof(float))
				{
					MethodInfo getMethod = prop.GetGetMethod(true);
					if (getMethod != null && !getMethod.IsStatic && getMethod.GetParameters().Length == 0)
					{
						getter = (Func<float>)Delegate.CreateDelegate(typeof(Func<float>), target, getMethod);
					}
				}
			}
			catch
			{
				getter = null;
			}
			try
			{
				if (target != null && prop != null && prop.CanWrite && prop.PropertyType == typeof(float))
				{
					MethodInfo setMethod = prop.GetSetMethod(true);
					if (setMethod != null && !setMethod.IsStatic && setMethod.GetParameters().Length == 1)
					{
						setter = (Action<float>)Delegate.CreateDelegate(typeof(Action<float>), target, setMethod);
					}
				}
			}
			catch
			{
				setter = null;
			}
		}

		public float Get()
		{
			if (target == null || (prop == null && getter == null))
			{
				return 0f;
			}
			float value;
			if (getter != null)
			{
				value = getter();
			}
			else
			{
				value = (float)prop.GetValue(target, null);
			}
			// Игра иногда отдаёт NaN/Infinity в только что созданных портах —
			// гасим это здесь, чтобы не плодить NaN в физике тормоза.
			return (float.IsNaN(value) || float.IsInfinity(value)) ? 0f : value;
		}

		public void Set(float val)
		{
			if (target == null)
			{
				return;
			}
			// +Infinity — это осмысленное значение для ограничителей тока
			// («снимаем ограничение»), и заменять его на ноль нельзя: ноль в
			// tractionGenerator.EXTERNAL_CURRENT_LIMIT_EXT_IN означает
			// «ток запрещён», и локомотив с места не трогается.
			// Отрицательную бесконечность тоже пропускаем как есть — это
			// единственный способ снять ограничение.
			if (float.IsNaN(val))
			{
				return;
			}
			if (float.IsNegativeInfinity(val))
			{
				val = float.NegativeInfinity;
			}
			// Пишем напрямую через свойство Value: Port.ExternalValueUpdate ругается
			// в лог на каждый порт не типа EXTERNAL_IN, а сеттер Value берёт любой тип.
			if (setter != null)
			{
				setter(val);
			}
			else if (prop != null && prop.CanWrite)
			{
				prop.SetValue(target, val, null);
			}
		}
	}
}
