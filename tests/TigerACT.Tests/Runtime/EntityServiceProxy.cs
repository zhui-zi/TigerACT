using System.Collections;
using System.Reflection;

public class EntityServiceProxy : DispatchProxy
{
    private Dictionary<string, object?> values = [];
    private IEnumerable? items;

    public static T Create<T>(Dictionary<string, object?> values, IEnumerable? items = null) where T : class
    {
        var result = Create<T, EntityServiceProxy>();
        var proxy = (EntityServiceProxy)(object)result;
        proxy.values = values;
        proxy.items = items;
        return result;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (method.Name == "GetEnumerator")
        {
            var element = method.ReturnType.IsGenericType ? method.ReturnType.GenericTypeArguments[0] : typeof(object);
            if (items is not null)
            {
                return method.ReturnType.IsGenericType
                    ? typeof(IEnumerable<>).MakeGenericType(element).GetMethod("GetEnumerator")!.Invoke(items, null)
                    : items.GetEnumerator();
            }
            return ((IEnumerable)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!).GetEnumerator();
        }
        if (values.TryGetValue(method.Name.Replace("get_", "", StringComparison.Ordinal), out var value))
        {
            return value is not null && !method.ReturnType.IsInstanceOfType(value)
                ? Convert.ChangeType(value, method.ReturnType) : value;
        }
        return method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null;
    }
}
