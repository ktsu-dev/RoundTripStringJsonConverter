// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.RoundTripStringJsonConverter.Tests;

using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// An interface whose only conversion method is <c>static abstract</c> has nothing the factory can call:
/// invoking the abstract method through reflection throws BadImageFormatException. The factory declines such
/// a type and leaves it to System.Text.Json (#163).
/// </summary>
[TestClass]
public class StaticAbstractConversionTests
{
	public interface IShape
	{
		public static abstract IShape Parse(string s);
	}

	public sealed class Circle : IShape
	{
		public double R { get; set; }

		public static IShape Parse(string s) => new Circle { R = double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) };

		public override string ToString() => R.ToString(System.Globalization.CultureInfo.InvariantCulture);
	}

	public interface IShape<TSelf> where TSelf : IShape<TSelf>
	{
		public static abstract IShape<TSelf> Parse(string s);
	}

	public sealed class Square : IShape<Square>
	{
		public double Side { get; set; }

		public static IShape<Square> Parse(string s) => new Square { Side = double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) };

		public override string ToString() => Side.ToString(System.Globalization.CultureInfo.InvariantCulture);
	}

	public sealed class Holder
	{
		public IShape? Shape { get; set; }
	}

	private static JsonSerializerOptions GetOptions() => new() { Converters = { new RoundTripStringJsonConverterFactory() } };

	[TestMethod]
	public void CanConvertShouldDeclineInterfaceWithOnlyStaticAbstractParse()
	{
		RoundTripStringJsonConverterFactory factory = new();

		Assert.IsFalse(factory.CanConvert(typeof(IShape)));
	}

	[TestMethod]
	public void CanConvertShouldDeclineSelfReferencingGenericInterfaceWithOnlyStaticAbstractParse()
	{
		RoundTripStringJsonConverterFactory factory = new();

		Assert.IsFalse(factory.CanConvert(typeof(IShape<Square>)));
	}

	[TestMethod]
	public void InterfacePropertyShouldBehaveAsWithoutTheFactory()
	{
		JsonSerializerOptions options = GetOptions();

		string json = JsonSerializer.Serialize(new Holder { Shape = new Circle { R = 2 } }, options);

		Assert.AreEqual(JsonSerializer.Serialize(new Holder { Shape = new Circle { R = 2 } }), json);
		Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<Holder>("{\"Shape\":\"2\"}", options));
	}
}
