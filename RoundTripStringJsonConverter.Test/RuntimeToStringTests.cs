// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.RoundTripStringJsonConverter.Tests;

using System.Globalization;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// An abstract base or an interface is converted on the promise that every derived type supplies its own
/// <c>ToString()</c>. A derived type that breaks that promise, through a record's generated <c>ToString()</c> or
/// none at all, would be written in a form the conversion method can't read back, so writing it fails instead
/// (ktsu-dev/RoundTripStringJsonConverter#154).
/// </summary>
[TestClass]
public class RuntimeToStringTests
{
	public interface IUserId
	{
		public static IUserId Parse(string s) => new UserId(s);
	}

	public sealed record UserId(string Value) : IUserId;

	public sealed record NamedUserId(string Value) : IUserId
	{
		public override string ToString() => Value;
	}

	public abstract class Money
	{
		public decimal Amount { get; set; }

		public static Money Parse(string s)
		{
			ArgumentNullException.ThrowIfNull(s);
			string[] parts = s.Split(' ');
			decimal amount = decimal.Parse(parts[0], CultureInfo.InvariantCulture);
			return parts[1] == "USD" ? new Usd { Amount = amount } : new Eur { Amount = amount };
		}
	}

	public sealed class Usd : Money
	{
		public override string ToString() => $"{Amount.ToString(CultureInfo.InvariantCulture)} USD";
	}

	public sealed class Eur : Money
	{
	}

	public sealed class Holder
	{
		public IUserId? Id { get; set; }

		public Money? Money { get; set; }
	}

	private static JsonSerializerOptions GetOptions() => new() { Converters = { new RoundTripStringJsonConverterFactory() } };

	[TestMethod]
	public void RecordWithGeneratedToStringBehindInterfaceShouldThrowAtWrite()
	{
		JsonSerializerOptions options = GetOptions();

		JsonException exception = Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Serialize(new Holder { Id = new UserId("u1") }, options));
		Assert.Contains(typeof(UserId).ToString(), exception.Message);
	}

	[TestMethod]
	public void SubclassWithoutToStringShouldThrowAtWriteNamingIt()
	{
		JsonSerializerOptions options = GetOptions();

		JsonException exception = Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Serialize(new Holder { Money = new Eur { Amount = 5m } }, options));
		Assert.Contains(typeof(Eur).ToString(), exception.Message);
	}

	[TestMethod]
	public void SubclassWithoutToStringShouldThrowAsDictionaryKey()
	{
		JsonSerializerOptions options = GetOptions();
		Dictionary<Money, int> dictionary = new() { [new Eur { Amount = 5m }] = 1 };

		Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Serialize(dictionary, options));
	}

	[TestMethod]
	public void SubclassWithoutToStringShouldThrowAsRootValue()
	{
		JsonSerializerOptions options = GetOptions();

		Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Serialize<Money>(new Eur { Amount = 5m }, options));
	}

	[TestMethod]
	public void DerivedTypesThatOverrideToStringShouldStillRoundTrip()
	{
		JsonSerializerOptions options = GetOptions();
		Holder holder = new() { Id = new NamedUserId("u1"), Money = new Usd { Amount = 5m } };

		string json = JsonSerializer.Serialize(holder, options);
		Holder? result = JsonSerializer.Deserialize<Holder>(json, options);

		Assert.AreEqual("{\"Id\":\"u1\",\"Money\":\"5 USD\"}", json);
		Assert.IsNotNull(result);
		Assert.AreEqual(5m, result.Money?.Amount);
		Assert.IsInstanceOfType<Usd>(result.Money);
	}
}
