using System.Globalization;
using Newtonsoft.Json;

namespace Esteira.Api.Serializacao
{
    // DateOnly <-> "yyyy-MM-dd" (ISO 8601) no JSON do Newtonsoft, que não tem suporte nativo ao tipo.
    public sealed class DateOnlyJsonConverter : JsonConverter
    {
        private const string Formato = "yyyy-MM-dd";

        public override bool CanConvert(Type objectType) => objectType == typeof(DateOnly) || objectType == typeof(DateOnly?);

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            if (value is DateOnly data)
                writer.WriteValue(data.ToString(Formato, CultureInfo.InvariantCulture));
            else
                writer.WriteNull();
        }

        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;

            // O Newtonsoft pode já ter convertido o texto em DateTime (DateParseHandling); pega o dia dos dois jeitos.
            return reader.Value switch
            {
                string texto when DateOnly.TryParseExact(texto, Formato, CultureInfo.InvariantCulture, DateTimeStyles.None, out var data) => data,
                DateTime momento => DateOnly.FromDateTime(momento),
                _ => throw new JsonSerializationException("A data deve estar no formato yyyy-MM-dd.")
            };
        }
    }
}
