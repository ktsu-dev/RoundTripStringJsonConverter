// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.RoundTripStringJsonConverter;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

/// <summary>
/// A factory for creating JSON converters that use a type's ToString and string conversion methods for serialization.
/// Supports various string conversion methods including FromString, Parse, Create, and Convert.
/// </summary>
public class RoundTripStringJsonConverterFactory : JsonConverterFactory
{
	/// <summary>
	/// Supported method names for string conversion, in order of preference.
	/// </summary>
	private static readonly string[] SupportedMethodNames = ["FromString", "Parse", "Create", "Convert"];

	/// <summary>
	/// Whether each runtime type written through an abstract or interface declared type overrides
	/// <see cref="object.ToString"/>, as <see cref="OverridesToString"/> decides it.
	/// </summary>
	private static readonly ConcurrentDictionary<Type, bool> RuntimeTypeOverridesToString = new();

	/// <summary>
	/// Built-in types that should not be converted by this converter.
	/// </summary>
	private static readonly HashSet<Type> BuiltInTypes = [
		typeof(string),
		typeof(int),
		typeof(long),
		typeof(double),
		typeof(decimal),
		typeof(bool),
		typeof(DateTime),
		typeof(DateTimeOffset),
		typeof(Guid),
		typeof(TimeSpan),
		typeof(object),
		typeof(Array),
		typeof(byte),
		typeof(sbyte),
		typeof(short),
		typeof(ushort),
		typeof(uint),
		typeof(ulong),
		typeof(float),
		typeof(char),
		typeof(IntPtr),
		typeof(UIntPtr)
	];

	/// <summary>
	/// Determines if a type is a built-in type that should not be converted.
	/// </summary>
	/// <param name="type">The type to check.</param>
	/// <returns>True if the type is a built-in type; otherwise, false.</returns>
	private static bool IsBuiltInType(Type type)
	{
		// Check exact type match
		if (BuiltInTypes.Contains(type))
		{
			return true;
		}

		// Leave enums to System.Text.Json, which writes them as numbers or through JsonStringEnumConverter.
		// Their only candidate is System.Enum's Parse<TEnum>(string), which would change the wire format.
		if (type.IsEnum)
		{
			return true;
		}

		// Check if it's a system type
		if (type.Namespace == "System" && type.Assembly == typeof(string).Assembly)
		{
			return true;
		}

		// Leave System.Text.Json's own types (JsonNode, JsonDocument, JsonElement, ...) to its built-in
		// converters. They have a usable Parse(string), but they serialize as JSON, not as a string.
		if (type.Namespace is not null &&
			(type.Namespace == "System.Text.Json" || type.Namespace.StartsWith("System.Text.Json.", StringComparison.Ordinal)))
		{
			return true;
		}

		// Check if it's a generic collection type
		if (type.IsGenericType)
		{
			Type genericTypeDefinition = type.GetGenericTypeDefinition();
			if (genericTypeDefinition == typeof(List<>) ||
				genericTypeDefinition == typeof(Dictionary<,>) ||
				genericTypeDefinition == typeof(IList<>) ||
				genericTypeDefinition == typeof(ICollection<>) ||
				genericTypeDefinition == typeof(IEnumerable<>) ||
				genericTypeDefinition == typeof(IDictionary<,>) ||
				genericTypeDefinition == typeof(Nullable<>))
			{
				return true;
			}
		}

		// Check if it's an array
		return type.IsArray;
	}

	/// <summary>
	/// Finds a suitable string conversion method for the specified type.
	/// </summary>
	/// <param name="type">The type to check for conversion methods.</param>
	/// <returns>The method info if found, null otherwise.</returns>
	private static MethodInfo? FindStringConversionMethod(Type type)
	{
		MethodInfo[] publicStaticMethods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy);

		// A generic method whose type parameter isn't its result type (Tagged FromString<TTag>(string))
		// can be closed over the type, but that is a guess at what the parameter means, and the guess
		// changes the value on every round trip when it is wrong (#145). Take such a method only when no
		// method of any name converts the type without guessing.
		return FindStringConversionMethodInTier(type, publicStaticMethods, allowGuessedClosure: false)
			?? FindStringConversionMethodInTier(type, publicStaticMethods, allowGuessedClosure: true);
	}

	/// <summary>
	/// Finds a suitable string conversion method for the specified type among its public static methods.
	/// </summary>
	/// <param name="type">The type to check for conversion methods.</param>
	/// <param name="publicStaticMethods">The type's public static methods.</param>
	/// <param name="allowGuessedClosure">Whether a generic method may be closed over the type when its type parameter is not its result type.</param>
	/// <returns>The method info if found, null otherwise.</returns>
	private static MethodInfo? FindStringConversionMethodInTier(Type type, MethodInfo[] publicStaticMethods, bool allowGuessedClosure)
	{
		foreach (string methodName in SupportedMethodNames)
		{
			MethodInfo[] methods = GetUsableConversionMethods(publicStaticMethods, methodName, type, allowGuessedClosure);

			// An IFormattable type can be written with the invariant culture, so prefer an overload that
			// reads it back with the invariant culture: otherwise a value written under one culture
			// (BigInteger's "−5" under sv-SE) can't be read under another. Failing that, prefer an exact
			// single-string overload. Otherwise take the first overload whose extra parameters can all be
			// supplied, so GetMethods() ordering can't pick one we can't call.
			MethodInfo? match =
				(typeof(IFormattable).IsAssignableFrom(type) ? methods.FirstOrDefault(TakesFormatProvider) : null)
				?? methods.FirstOrDefault(m => m.GetParameters().Length == 1)
				?? methods.FirstOrDefault();
			if (match is not null)
			{
				return match;
			}
		}
		return null;
	}

	/// <summary>
	/// Finds the single-string overload a value may have been written for before an invariant-culture
	/// overload was preferred over it by <see cref="FindStringConversionMethod"/>. Such a value was
	/// written in whatever culture the writing process had, so it is read with this overload, in the
	/// current culture, when the invariant overload can't read it.
	/// </summary>
	/// <param name="type">The type to convert to.</param>
	/// <param name="conversionMethod">The method chosen by <see cref="FindStringConversionMethod"/>.</param>
	/// <returns>The single-string overload, or null if there is nothing to fall back to.</returns>
	private static MethodInfo? FindCurrentCultureFallbackMethod(Type type, MethodInfo? conversionMethod)
	{
		if (conversionMethod is null || !TakesFormatProvider(conversionMethod) || !typeof(IFormattable).IsAssignableFrom(type))
		{
			return null;
		}

		MethodInfo[] publicStaticMethods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy);
		return GetUsableConversionMethods(publicStaticMethods, conversionMethod.Name, type, IsGuessedClosure(conversionMethod))
			.FirstOrDefault(m => m.GetParameters().Length == 1);
	}

	/// <summary>
	/// Gets the overloads of a conversion method that can convert a string to the specified type, with
	/// generic candidates closed over the type and those that can't be closed or can't be called dropped.
	/// </summary>
	/// <param name="publicStaticMethods">The type's public static methods.</param>
	/// <param name="methodName">The conversion method name.</param>
	/// <param name="type">The type to convert to.</param>
	/// <param name="allowGuessedClosure">Whether a generic method may be closed over the type when its type parameter is not its result type.</param>
	/// <returns>The usable overloads.</returns>
	private static MethodInfo[] GetUsableConversionMethods(MethodInfo[] publicStaticMethods, string methodName, Type type, bool allowGuessedClosure) =>
		[.. publicStaticMethods
			.Where(m => m.Name == methodName && !IsDeclaredOnRuntimeBase(m))
			.Where(m => allowGuessedClosure || !IsGuessedClosure(m))
			.Select(m => CloseOverType(m, type))
			.OfType<MethodInfo>()
			.Where(m => IsUsableConversionMethod(m, type))];

	/// <summary>
	/// Determines whether a conversion method takes an <see cref="IFormatProvider"/>, which
	/// <see cref="BuildArguments"/> supplies as the invariant culture.
	/// </summary>
	/// <param name="method">The conversion method.</param>
	/// <returns>True if the method takes an <see cref="IFormatProvider"/>; otherwise, false.</returns>
	private static bool TakesFormatProvider(MethodInfo method) =>
		method.GetParameters().Any(p => p.ParameterType == typeof(IFormatProvider));

	/// <summary>
	/// Determines whether a method is inherited from <see cref="Enum"/>, <see cref="ValueType"/> or <see cref="object"/>
	/// rather than declared by the type or a user base class. Closing System.Enum's generic Parse over a type
	/// would otherwise make it look like that type's own conversion method.
	/// </summary>
	/// <param name="method">The candidate method.</param>
	/// <returns>True if the method is declared on one of the runtime base types; otherwise, false.</returns>
	private static bool IsDeclaredOnRuntimeBase(MethodInfo method) =>
		method.DeclaringType == typeof(Enum) ||
		method.DeclaringType == typeof(ValueType) ||
		method.DeclaringType == typeof(object);

	/// <summary>
	/// Determines whether a method can convert a string to the specified type: it has a body, its first
	/// parameter is a string, it returns the type, and every further parameter is an
	/// <see cref="IFormatProvider"/> or optional.
	/// </summary>
	/// <remarks>
	/// An interface's <c>static abstract</c> member has no body to invoke: reflection rejects the call with
	/// <see cref="BadImageFormatException"/>, so such a method can't be used (#163).
	/// </remarks>
	/// <param name="method">The candidate method.</param>
	/// <param name="type">The type to convert to.</param>
	/// <returns>True if the method can be invoked by <see cref="BuildArguments"/>; otherwise, false.</returns>
	private static bool IsUsableConversionMethod(MethodInfo method, Type type)
	{
		ParameterInfo[] parameters = method.GetParameters();
		return !method.IsAbstract &&
			parameters.Length > 0 &&
			parameters[0].ParameterType == typeof(string) &&
			parameters.Skip(1).All(p => p.ParameterType == typeof(IFormatProvider) || p.IsOptional) &&
			method.ReturnType == type;
	}

	/// <summary>
	/// Determines whether closing a generic method over the type to convert to would be a guess: it is
	/// generic, but its single type parameter is not its return type, so nothing says the parameter
	/// stands for that type. <c>static T FromString&lt;T&gt;(string)</c> is not a guess.
	/// </summary>
	/// <param name="method">The candidate method, open or closed.</param>
	/// <returns>True if closing the method over the type would be a guess; otherwise, false.</returns>
	private static bool IsGuessedClosure(MethodInfo method)
	{
		if (!method.IsGenericMethod)
		{
			return false;
		}

		MethodInfo definition = method.IsGenericMethodDefinition ? method : method.GetGenericMethodDefinition();
		Type[] typeParameters = definition.GetGenericArguments();
		return typeParameters.Length != 1 || definition.ReturnType != typeParameters[0];
	}

	/// <summary>
	/// Closes a generic method definition over the specified type, so that it can be checked and invoked.
	/// </summary>
	/// <param name="method">The candidate method.</param>
	/// <param name="type">The type to convert to.</param>
	/// <returns>The method itself if it is not generic, the closed method, or null if it cannot be closed over the type.</returns>
	private static MethodInfo? CloseOverType(MethodInfo method, Type type)
	{
		if (!method.IsGenericMethodDefinition)
		{
			return method;
		}

		try
		{
			return method.MakeGenericMethod(type);
		}
		catch (ArgumentException)
		{
			// The method has more than one type parameter, or the type violates a constraint
			return null;
		}
	}

	/// <summary>
	/// Builds the argument list for a conversion method accepted by <see cref="IsUsableConversionMethod"/>.
	/// An <see cref="IFormatProvider"/> gets the invariant culture and an optional parameter gets its default.
	/// </summary>
	/// <param name="method">The conversion method.</param>
	/// <param name="value">The string to convert.</param>
	/// <returns>The arguments to invoke the method with.</returns>
	private static object?[] BuildArguments(MethodInfo method, string value)
	{
		ParameterInfo[] parameters = method.GetParameters();
		object?[] arguments = new object?[parameters.Length];
		arguments[0] = value;
		for (int i = 1; i < parameters.Length; i++)
		{
			ParameterInfo parameter = parameters[i];
			arguments[i] = parameter.ParameterType == typeof(IFormatProvider)
				? CultureInfo.InvariantCulture
				: GetOptionalArgument(parameter);
		}

		return arguments;
	}

	/// <summary>
	/// Gets the argument for an optional parameter, as the C# compiler would pass it when the caller omits it.
	/// </summary>
	/// <param name="parameter">The optional parameter.</param>
	/// <returns>
	/// <see cref="Type.Missing"/> when the parameter declares a default, so reflection substitutes that default;
	/// otherwise the default of the parameter's type. Reflection only substitutes a declared default, so passing
	/// <see cref="Type.Missing"/> for an <c>[Optional]</c> parameter with none fails the call.
	/// </returns>
	private static object? GetOptionalArgument(ParameterInfo parameter)
	{
		if (parameter.HasDefaultValue)
		{
			return Type.Missing;
		}

		Type type = parameter.ParameterType;
		return type.IsValueType && Nullable.GetUnderlyingType(type) is null
			? Activator.CreateInstance(type)
			: null;
	}

	/// <summary>
	/// Determines whether the specified type can be converted by this factory.
	/// </summary>
	/// <param name="typeToConvert">The type to check for conversion capability.</param>
	/// <returns>True if the type can be converted; otherwise, false.</returns>
	public override bool CanConvert(Type typeToConvert)
	{
		Ensure.NotNull(typeToConvert, nameof(typeToConvert));

		// Don't convert built-in types
		if (IsBuiltInType(typeToConvert))
		{
			return false;
		}

		// Leave a type that names another converter with [JsonConverter] to that converter. Converters in
		// JsonSerializerOptions.Converters outrank a type-level attribute, so without this check registering
		// the factory would silently change the wire format of such a type. An attribute that names this
		// factory is the type opting in, so keep converting it: System.Text.Json instantiates the factory
		// from the attribute and throws if CanConvert then declines. System.Text.Json reads the attribute
		// with inherit: false, and so do we.
		Type declaredType = Nullable.GetUnderlyingType(typeToConvert) ?? typeToConvert;
		JsonConverterAttribute? converterAttribute = declaredType.GetCustomAttribute<JsonConverterAttribute>(inherit: false);
		if (converterAttribute is not null
			&& (converterAttribute.ConverterType is null
				|| !typeof(RoundTripStringJsonConverterFactory).IsAssignableFrom(converterAttribute.ConverterType)))
		{
			return false;
		}

		// Leave a type with System.Text.Json polymorphism configured through [JsonPolymorphic] or
		// [JsonDerivedType] to System.Text.Json. Its polymorphic resolver throws NotSupportedException on
		// every read and write of the declared type once a custom converter claims it. System.Text.Json reads
		// these attributes with inherit: false, and so do we. Polymorphism configured only through a contract
		// resolver (JsonTypeInfo.PolymorphismOptions) can't be seen from here.
		if (declaredType.IsDefined(typeof(JsonPolymorphicAttribute), inherit: false)
			|| declaredType.IsDefined(typeof(JsonDerivedTypeAttribute), inherit: false))
		{
			return false;
		}

		// Writing uses ToString, so a type that never overrides it would be written as its type name
		if (!OverridesToString(typeToConvert))
		{
			return false;
		}

		// Check if we can find a string conversion method for this type
		return FindStringConversionMethod(typeToConvert) is not null;
	}

	/// <summary>
	/// Determines whether a type overrides <see cref="object.ToString"/>, itself or through a base class
	/// below <see cref="object"/> and <see cref="ValueType"/>. Without an override, <c>ToString()</c>
	/// returns the type's name and the value's data would be lost on write. An abstract class or an
	/// interface passes: no instance of it exists, so the value written is always a derived or implementing
	/// type, which supplies <c>ToString()</c> itself. That derived type is checked here too, when a value
	/// is written (see <c>EnsureRuntimeTypeOverridesToString</c>).
	/// </summary>
	/// <remarks>
	/// The <c>ToString()</c> the compiler synthesizes for a <c>record</c> or <c>record struct</c> does not
	/// count: it prints the debug form <c>TypeName { Prop = value }</c>, which no conversion method reads
	/// back. A record that declares its own <c>ToString()</c>, or inherits a sealed one, still counts,
	/// because the compiler then synthesizes nothing.
	/// </remarks>
	/// <param name="type">The type to check.</param>
	/// <returns>True if <c>ToString()</c> is overridden, or the type is abstract or an interface; otherwise, false.</returns>
	private static bool OverridesToString(Type type)
	{
		// Interfaces are abstract too, and expose no object members to look up
		if (type.IsAbstract)
		{
			return true;
		}

		MethodInfo? toString = type.GetMethod(nameof(ToString), BindingFlags.Public | BindingFlags.Instance, binder: null, Type.EmptyTypes, modifiers: null);
		return toString is not null
			&& toString.DeclaringType != typeof(object)
			&& toString.DeclaringType != typeof(ValueType)
			&& !toString.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);
	}

	/// <summary>
	/// Creates a JSON converter for the specified type.
	/// </summary>
	/// <param name="typeToConvert">The type to create a converter for.</param>
	/// <param name="options">Options to control the behavior during serialization and deserialization.</param>
	/// <returns>A JSON converter for the specified type.</returns>
	public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
	{
		Ensure.NotNull(typeToConvert, nameof(typeToConvert));
		Ensure.NotNull(options, nameof(options));
		Type converterType = typeof(RoundTripStringJsonConverter<>).MakeGenericType(typeToConvert);
		return (JsonConverter)Activator.CreateInstance(converterType, BindingFlags.Instance | BindingFlags.Public, binder: null, args: null, culture: null)!;
	}

	/// <summary>
	/// JSON converter that uses a type's ToString and string conversion methods for serialization.
	/// Supports various string conversion methods including FromString, Parse, Create, and Convert.
	/// </summary>
	/// <typeparam name="T">The type to be converted.</typeparam>
	[SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses", Justification = "Instantiated via reflection in CreateConverter using Activator.CreateInstance")]
	private sealed class RoundTripStringJsonConverter<T> : JsonConverter<T>
	{
		private static readonly MethodInfo? StringConversionMethod = FindStringConversionMethod(typeof(T));

		/// <summary>
		/// Whether the conversion method is handed the invariant culture by <see cref="BuildArguments"/>,
		/// in which case values must be written with the invariant culture too.
		/// </summary>
		private static readonly bool ReadsWithInvariantCulture =
			StringConversionMethod is not null && TakesFormatProvider(StringConversionMethod);

		/// <summary>
		/// The single-string overload that reads values written in the current culture, before
		/// <see cref="StringConversionMethod"/> was preferred over it, or null if there is none.
		/// </summary>
		private static readonly MethodInfo? CurrentCultureFallbackMethod = FindCurrentCultureFallbackMethod(typeof(T), StringConversionMethod);

		/// <summary>
		/// Formats a value in the culture its conversion method reads it back with: the invariant culture
		/// when the method takes an <see cref="IFormatProvider"/>, otherwise whatever <c>ToString()</c> uses.
		/// A value that is not <see cref="IFormattable"/> has no way to be handed a culture, so its
		/// <c>ToString()</c> runs with the current culture set to the invariant culture instead.
		/// </summary>
		/// <param name="value">The value to format.</param>
		/// <returns>The string representation of the value.</returns>
		private static string? FormatValue(T value)
		{
			if (!ReadsWithInvariantCulture || value is null)
			{
				return value?.ToString();
			}

			if (value is IFormattable formattable)
			{
				return formattable.ToString(null, CultureInfo.InvariantCulture);
			}

			// Assigning the original culture back would pin it: a thread that never set a culture reads
			// DefaultThreadCurrentCulture live, and an explicit assignment stays in the caller's execution
			// context, so later default changes would stop reaching it and everything it starts. Running in
			// a copy of the context discards the switch instead. The restore still runs for .NET Framework,
			// where the culture is thread-static rather than part of the context, and when flow is suppressed.
			ExecutionContext? context = ExecutionContext.Capture();
			if (context is null)
			{
				return ToStringInInvariantCulture(value);
			}

			using (context)
			{
				string? result = null;
				ExecutionContext.Run(context, _ => result = ToStringInInvariantCulture(value), null);
				return result;
			}
		}

		/// <summary>
		/// Runs a value's <c>ToString()</c> with the current culture set to the invariant culture.
		/// </summary>
		/// <param name="value">The value to format.</param>
		/// <returns>The value's string representation.</returns>
		private static string? ToStringInInvariantCulture(T value)
		{
			CultureInfo originalCulture = CultureInfo.CurrentCulture;
			try
			{
				CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
				return value?.ToString();
			}
			finally
			{
				CultureInfo.CurrentCulture = originalCulture;
			}
		}

		/// <summary>
		/// Formats a non-null value for writing, refusing a <c>ToString()</c> that returns null.
		/// Written as a JSON <c>null</c>, such a value can't be read back: a value type rejects the token and a
		/// reference type reads it as a null reference. Written as a property name, it would become <c>""</c>,
		/// which reads back through the conversion method as a different value. Failing here surfaces the
		/// problem when the document is saved rather than when it is next loaded.
		/// </summary>
		/// <param name="value">The value to format.</param>
		/// <returns>The string representation of the value.</returns>
		/// <exception cref="JsonException">Thrown when the value's <c>ToString()</c> returns null.</exception>
		private static string FormatNonNullValue(T value)
		{
			EnsureRuntimeTypeOverridesToString(value);
			return FormatValue(value)
				?? throw new JsonException($"Cannot write a {typeof(T)} because its ToString() returned null, which {nameof(RoundTripStringJsonConverterFactory)} can't read back.");
		}

		/// <summary>
		/// Refuses a value whose runtime type doesn't supply its own <c>ToString()</c>, when the declared type
		/// is abstract or an interface. <see cref="CanConvert"/> lets such a declared type through on the
		/// assumption that every derived type overrides <c>ToString()</c>; a derived type that doesn't, or a
		/// record relying on its generated debug form, would otherwise be written as a string no conversion
		/// method reads back.
		/// </summary>
		/// <param name="value">The value to be written.</param>
		/// <exception cref="JsonException">Thrown when the value's runtime type doesn't override <c>ToString()</c>.</exception>
		private static void EnsureRuntimeTypeOverridesToString(T value)
		{
			if (!typeof(T).IsAbstract || value is null)
			{
				return;
			}

			Type runtimeType = value.GetType();
			if (!RuntimeTypeOverridesToString.GetOrAdd(runtimeType, OverridesToString))
			{
				throw new JsonException($"Cannot write a {runtimeType} as {typeof(T)} because {runtimeType} doesn't override ToString(), so {nameof(RoundTripStringJsonConverterFactory)} can't write it in a form that reads back.");
			}
		}

		/// <summary>
		/// Gets a value indicating whether null values should be handled by this converter.
		/// Only reference types handle null here. For a value type, System.Text.Json rejects a null token
		/// with a <see cref="JsonException"/>, and a <see cref="Nullable{T}"/> wrapper reads it as null.
		/// </summary>
		public override bool HandleNull => !typeof(T).IsValueType;

		/// <summary>
		/// Reads and converts the JSON to the specified type.
		/// </summary>
		/// <param name="reader">The reader to read the JSON from.</param>
		/// <param name="typeToConvert">The type to convert to.</param>
		/// <param name="options">Options to control the behavior during serialization and deserialization.</param>
		/// <returns>The converted value.</returns>
		public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			Ensure.NotNull(typeToConvert, nameof(typeToConvert));

			if (reader.TokenType == JsonTokenType.Null)
			{
				return default;
			}

			if (reader.TokenType != JsonTokenType.String)
			{
				throw new JsonException($"Expected string token, got {reader.TokenType}");
			}

			string? stringValue = reader.GetString();
			Ensure.NotNull(stringValue, nameof(stringValue));

			return InvokeStringConversionMethod(stringValue);
		}

#if NET6_0_OR_GREATER || NETSTANDARD2_0_OR_GREATER
		/// <summary>
		/// Reads and converts the JSON to the specified type as a property name.
		/// </summary>
		/// <param name="reader">The reader to read the JSON from.</param>
		/// <param name="typeToConvert">The type to convert to.</param>
		/// <param name="options">Options to control the behavior during serialization and deserialization.</param>
		/// <returns>The converted value.</returns>
		public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			Ensure.NotNull(typeToConvert, nameof(typeToConvert));

			string? stringValue = reader.GetString();
			Ensure.NotNull(stringValue, nameof(stringValue));

			return InvokeStringConversionMethod(stringValue);
		}
#endif

		/// <summary>
		/// Invokes the type's string conversion method on the specified value. If that reads with the
		/// invariant culture and rejects the value, the value may have been written in the current culture
		/// before the invariant overload was preferred, so it is read with the single-string overload instead.
		/// </summary>
		/// <param name="stringValue">The string to convert.</param>
		/// <returns>The converted value.</returns>
		private static T InvokeStringConversionMethod(string stringValue)
		{
			if (CurrentCultureFallbackMethod is null)
			{
				return Invoke(StringConversionMethod!, stringValue);
			}

			try
			{
				return Invoke(StringConversionMethod!, stringValue);
			}
			catch (Exception ex) when (IsParseFailure(ex))
			{
				try
				{
					return Invoke(CurrentCultureFallbackMethod, stringValue);
				}
				catch (Exception fallbackEx) when (IsParseFailure(fallbackEx))
				{
					// Report the invariant overload's failure, since that is the format values are written in
					System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
					throw;
				}
			}
		}

		/// <summary>
		/// Determines whether an exception from a conversion method means it could not read the string.
		/// </summary>
		/// <param name="ex">The exception thrown by the conversion method.</param>
		/// <returns>True if the string was rejected; otherwise, false.</returns>
		private static bool IsParseFailure(Exception ex) => ex is FormatException or OverflowException or ArgumentException;

		/// <summary>
		/// Invokes a conversion method on the specified value.
		/// </summary>
		/// <param name="method">The conversion method.</param>
		/// <param name="stringValue">The string to convert.</param>
		/// <returns>The converted value.</returns>
#if NET
		// Let the conversion method's exception propagate as it was thrown, keeping its type and stack trace
		private static T Invoke(MethodInfo method, string stringValue) =>
			(T)method.Invoke(null, BindingFlags.DoNotWrapExceptions, binder: null, BuildArguments(method, stringValue), culture: null)!;
#else
		private static T Invoke(MethodInfo method, string stringValue)
		{
			try
			{
				return (T)method.Invoke(null, BuildArguments(method, stringValue))!;
			}
			catch (TargetInvocationException ex) when (ex.InnerException is not null)
			{
				// Unwrap the inner exception, keeping both its type and the stack trace from the conversion method
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
				throw;
			}
		}
#endif

		/// <summary>
		/// Writes the specified value as JSON.
		/// </summary>
		/// <param name="writer">The writer to write the JSON to.</param>
		/// <param name="value">The value to write.</param>
		/// <param name="options">Options to control the behavior during serialization and deserialization.</param>
		public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
		{
			Ensure.NotNull(writer, nameof(writer));
			if (value is null)
			{
				writer.WriteNullValue();
				return;
			}

			writer.WriteStringValue(FormatNonNullValue(value));
		}

#if NET6_0_OR_GREATER || NETSTANDARD2_0_OR_GREATER
		/// <summary>
		/// Writes the specified value as a JSON property name.
		/// </summary>
		/// <param name="writer">The writer to write the JSON to.</param>
		/// <param name="value">The value to write.</param>
		/// <param name="options">Options to control the behavior during serialization and deserialization.</param>
		public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
		{
			Ensure.NotNull(writer, nameof(writer));

#pragma warning disable KTSU0004 // Use Ensure.NotNull instead of manual null check
			if (value is null)
			{
				throw new ArgumentNullException(nameof(value));
			}
#pragma warning restore KTSU0004 // Use Ensure.NotNull instead of manual null check

			writer.WritePropertyName(FormatNonNullValue(value));
		}
#endif
	}
}
