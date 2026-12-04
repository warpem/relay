using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Refund.Services.LiveSession;
/// <summary>
/// The key a stage result is recorded with: a hash of everything it was made from, so a result made otherwise is not
/// taken for current. Saved sessions hold these keys; changing how they are computed redoes every saved result.
/// </summary>
internal static class StageKey
{
    // Decimals are hashed by value: 2.7 and 2.70 are the same setting, as WarpSession.ChangedSettings compares them.
    internal static ulong Fingerprint(object value)=>BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value,Options))),0);
    private static readonly JsonSerializerOptions Options=new(){NumberHandling=JsonNumberHandling.AllowNamedFloatingPointLiterals,Converters={new DecimalByValue()}};
    /// <summary>Writes decimals by value, as keys hash them; setting diffs compare them so.</summary>
    internal sealed class DecimalByValue:JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)=>reader.GetDecimal();
        // Division by one with the most decimal places drops trailing zeros.
        public override void Write(Utf8JsonWriter writer,decimal value,JsonSerializerOptions options)=>writer.WriteNumberValue(value/1.0000000000000000000000000000m);
    }
}
