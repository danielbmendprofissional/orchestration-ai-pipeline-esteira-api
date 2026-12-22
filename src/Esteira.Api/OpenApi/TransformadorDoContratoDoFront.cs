using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Esteira.Api.OpenApi
{
    // X7: o documento `v1` é descrito pelo System.Text.Json, mas quem serializa é o Newtonsoft (NullValueHandling.Ignore). O front gera
    // os tipos do documento; aqui ele passa a dizer o que o JSON faz. Só muda o documento, nunca o tráfego.
    public static class TransformadorDoContratoDoFront
    {
        public static Task Aplicar(OpenApiSchema schema, OpenApiSchemaTransformerContext contexto, CancellationToken cancellationToken)
        {
            // Número é sempre escrito como número; o "ou texto" vem da leitura tolerante do System.Text.Json.
            SoNumero(schema);
            if (contexto.JsonTypeInfo.Kind != JsonTypeInfoKind.Object || schema.Properties is null)
                return Task.CompletedTask;

            var deRequest = contexto.JsonTypeInfo.Type.Name.EndsWith("Request", StringComparison.Ordinal);
            foreach (var campo in contexto.JsonTypeInfo.Properties)
            {
                if (!schema.Properties.TryGetValue(campo.Name, out var propriedade))
                    continue;

                // Com `default`, o openapi-typescript marca a propriedade como sempre presente.
                if (propriedade is OpenApiSchema comDefault)
                    comDefault.Default = null;

                // Nulo não vai no JSON: nem obrigatório, nem anulável.
                if (campo.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), true)
                        .OfType<JsonIgnoreAttribute>().Any(a => a.Condition == JsonIgnoreCondition.WhenWritingNull) == true)
                {
                    schema.Required?.Remove(campo.Name);
                    SemNulo(propriedade);
                }
                // No corpo recebido, campo ausente e campo nulo são a mesma coisa.
                else if (deRequest && AceitaNulo(propriedade))
                    schema.Required?.Remove(campo.Name);
            }

            return Task.CompletedTask;
        }

        private static void SoNumero(OpenApiSchema schema)
        {
            if (schema.Type is { } tipo && tipo.HasFlag(JsonSchemaType.String) && (tipo & (JsonSchemaType.Integer | JsonSchemaType.Number)) != 0)
            {
                schema.Type = tipo & ~JsonSchemaType.String;
                schema.Pattern = null;
            }
        }

        // Nulável por referência a outro schema: o ASP.NET só marca a propriedade aqui e monta o `oneOf` com null depois.
        private const string MarcaDeNulavel = "x-is-nullable-property";

        private static bool AceitaNulo(IOpenApiSchema schema)
            => schema.Type?.HasFlag(JsonSchemaType.Null) == true
                || (schema as OpenApiSchema)?.Metadata?.ContainsKey(MarcaDeNulavel) == true;

        private static void SemNulo(IOpenApiSchema schema)
        {
            if (schema is not OpenApiSchema proprio)
                return;
            proprio.Metadata?.Remove(MarcaDeNulavel);
            if (proprio.Type is { } tipo)
                proprio.Type = tipo & ~JsonSchemaType.Null;
        }
    }
}
