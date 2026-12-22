using System.Reflection;
using Esteira.Application.Entregas.Queries.Listar;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Esteira.Api.Serializacao
{
    // A API omite nulos (NullValueHandling.Ignore). No item da lista de Entregas (E1c) o contrato distingue "nulo" (`nome`, `vezDe`,
    // `versao`: sai `null`) de "omitido" (`liberacao`), então esses três saem sempre.
    public sealed class ContratoComNulosResolver : DefaultContractResolver
    {
        private static readonly HashSet<(Type, string)> ComNulo =
        [
            (typeof(EntregaNaListaDto), nameof(EntregaNaListaDto.Nome)),
            (typeof(EntregaNaListaDto), nameof(EntregaNaListaDto.VezDe)),
            (typeof(FluxoNaListaDto), nameof(FluxoNaListaDto.Versao))
        ];

        protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
        {
            var propriedade = base.CreateProperty(member, memberSerialization);
            if (member.DeclaringType is { } tipo && ComNulo.Contains((tipo, member.Name)))
                propriedade.NullValueHandling = NullValueHandling.Include;
            return propriedade;
        }
    }
}
