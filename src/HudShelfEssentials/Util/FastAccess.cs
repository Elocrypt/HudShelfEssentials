using System;
using System.Linq.Expressions;
using System.Reflection;

namespace HudShelf.Essentials.Util;

/// <summary>
/// Compiled accessors for members resolved by reflection. Used on
/// per-frame paths, where <see cref="FieldInfo.GetValue"/>,
/// <see cref="PropertyInfo.SetValue(object, object)"/> and
/// <see cref="MethodBase.Invoke(object, object[])"/> cost a reflection
/// call plus boxing on every frame.
/// </summary>
/// <remarks>
/// Values are converted to and from the member's real type inside the
/// compiled expression, so a <c>float</c> property can be set from an
/// <c>int</c> and so on. Members of non-public types work because
/// expression compilation skips visibility checks.
/// </remarks>
internal static class FastAccess
{
    /// <summary>Compile a getter for an instance field, converted to <typeparamref name="T"/>.</summary>
    public static Func<object, T>? Getter<T>(FieldInfo? field)
    {
        if (field == null || field.DeclaringType == null) return null;

        var target = Expression.Parameter(typeof(object), "target");
        var body = Expression.Convert(
            Expression.Field(Expression.Convert(target, field.DeclaringType), field),
            typeof(T));
        return Expression.Lambda<Func<object, T>>(body, target).Compile();
    }

    /// <summary>Compile a setter for an instance field, converting from <typeparamref name="T"/>.</summary>
    public static Action<object, T>? Setter<T>(FieldInfo? field)
    {
        if (field == null || field.DeclaringType == null || field.IsInitOnly) return null;

        var target = Expression.Parameter(typeof(object), "target");
        var value = Expression.Parameter(typeof(T), "value");
        var body = Expression.Assign(
            Expression.Field(Expression.Convert(target, field.DeclaringType), field),
            Expression.Convert(value, field.FieldType));
        return Expression.Lambda<Action<object, T>>(body, target, value).Compile();
    }

    /// <summary>Compile a setter for an instance property, converting from <typeparamref name="T"/>.</summary>
    public static Action<object, T>? Setter<T>(PropertyInfo? property)
    {
        if (property == null || property.DeclaringType == null || !property.CanWrite) return null;

        var target = Expression.Parameter(typeof(object), "target");
        var value = Expression.Parameter(typeof(T), "value");
        var body = Expression.Assign(
            Expression.Property(Expression.Convert(target, property.DeclaringType), property),
            Expression.Convert(value, property.PropertyType));
        return Expression.Lambda<Action<object, T>>(body, target, value).Compile();
    }

    /// <summary>Compile a getter for a static property or field, typed as object.</summary>
    public static Func<object?> StaticGetter(MemberInfo member)
    {
        Expression access = member switch
        {
            PropertyInfo p => Expression.Property(null, p),
            FieldInfo f    => Expression.Field(null, f),
            _ => throw new ArgumentException($"Unsupported member type {member.MemberType}.", nameof(member)),
        };
        return Expression.Lambda<Func<object?>>(Expression.Convert(access, typeof(object))).Compile();
    }

    /// <summary>Compile a call to a parameterless instance method, discarding any result.</summary>
    public static Action<object>? Invoker(MethodInfo? method)
    {
        if (method == null || method.DeclaringType == null || method.GetParameters().Length != 0) return null;

        var target = Expression.Parameter(typeof(object), "target");
        Expression call = Expression.Call(Expression.Convert(target, method.DeclaringType), method);
        return Expression.Lambda<Action<object>>(call, target).Compile();
    }
}
