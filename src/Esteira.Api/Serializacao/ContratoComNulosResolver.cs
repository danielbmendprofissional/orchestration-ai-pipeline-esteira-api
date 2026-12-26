using System.Reflection;
using Esteira.Application.Entregas.Backups;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Entregas.Queries.Listar;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Esteira.Api.Serializacao
{
    // A API omite nulos (NullValueHandling.Ignore). No item da lista de Entregas (E1c) o contrato distingue "nulo" (`nome`, `vezDe`,
    // `versao`: sai `null`) de "omitido" (`liberacao`), então esses três saem sempre. O GET /hotfixes (E3c) e os backups (X4) também.
    public sealed class ContratoComNulosResolver : DefaultContractResolver
    {
        private static readonly HashSet<(Type, string)> ComNulo =
        [
            (typeof(EntregaNaListaDto), nameof(EntregaNaListaDto.Nome)),
            (typeof(EntregaNaListaDto), nameof(EntregaNaListaDto.VezDe)),
            (typeof(FluxoNaListaDto), nameof(FluxoNaListaDto.Versao)),
            (typeof(BackupDaEntregaDto), nameof(BackupDaEntregaDto.Versao)),
            // E3c.3: no GET /hotfixes todo campo do item e da MR vem sempre.
            (typeof(HotfixNaListaDto), nameof(HotfixNaListaDto.LinkIssue)),
            (typeof(HotfixNaListaDto), nameof(HotfixNaListaDto.Projeto)),
            (typeof(HotfixNaListaDto), nameof(HotfixNaListaDto.Executor)),
            (typeof(HotfixNaListaDto), nameof(HotfixNaListaDto.PedidoPor)),
            (typeof(HotfixNaListaDto), nameof(HotfixNaListaDto.PedidoEm)),
            (typeof(HotfixNaListaDto), nameof(HotfixNaListaDto.Mr)),
            (typeof(HotfixNaListaDto), nameof(HotfixNaListaDto.EntregaId)),
            (typeof(MrDaListaDeHotfixDto), nameof(MrDaListaDeHotfixDto.Repositorio)),
            (typeof(MrDaListaDeHotfixDto), nameof(MrDaListaDeHotfixDto.Link)),
            (typeof(MrDaListaDeHotfixDto), nameof(MrDaListaDeHotfixDto.StatusPipeline))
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
