using System.Text.Json;
using System.Text.Json.Serialization;

namespace TabloTV.Core;

/// <summary>
/// Port of the Swift app's <c>Lossy&lt;T&gt;</c>: swallows per-item decode
/// failures so one odd object (a manual recording with a different shape, a USB
/// drive mid-format) can't sink a whole response.
/// </summary>
public readonly struct Lossy<T>
{
    public T? Value { get; init; }
}

/// <summary>
/// Supplies <see cref="LossyConverter{T}"/> for any <see cref="Lossy{T}"/>.
/// </summary>
public sealed class LossyConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) =>
        typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(Lossy<>);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        Type inner = typeToConvert.GetGenericArguments()[0];
        return (JsonConverter)Activator.CreateInstance(
            typeof(LossyConverter<>).MakeGenericType(inner))!;
    }
}

internal sealed class LossyConverter<T> : JsonConverter<Lossy<T>>
{
    public override Lossy<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // Parse the element out first, then bind. A failed bind mid-stream would
        // leave the reader at an arbitrary depth and corrupt everything after
        // it; ParseValue always consumes exactly one complete value, so a
        // rejected item costs only itself.
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        try
        {
            return new Lossy<T> { Value = document.RootElement.Deserialize<T>(options) };
        }
        catch (JsonException)
        {
            return default;
        }
        catch (NotSupportedException)
        {
            return default;
        }
    }

    public override void Write(Utf8JsonWriter writer, Lossy<T> value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Lossy<T> is decode-only.");
}
