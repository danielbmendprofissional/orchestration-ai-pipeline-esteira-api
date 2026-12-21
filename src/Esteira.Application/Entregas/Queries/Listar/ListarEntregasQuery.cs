using System.Text.Json.Serialization;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Queries.Listar
{
    // A Entrega da página (com Fluxos, Fatias e Etapas) e os nomes que o item precisa.
    public sealed record EntregaDaLista(EntregaEntity Entrega, Guid AplicacaoPublicId, string AplicacaoNome, IReadOnlyList<ProjetoDoFluxo> Projetos);

    // As abas da lista, pela situação gravada: a Encerrada com todos os Fluxos superados conta em `canceladas`.
    public static class GruposDeEntrega
    {
        public const string Abertas = "abertas", Concluidas = "concluidas", Canceladas = "canceladas", Todas = "todas";

        public static bool Valido(string grupo) => grupo is Abertas or Concluidas or Canceladas or Todas;
    }

    // AplicacaoIds vazio = sem filtro. O filtro só restringe o que o papel já deixa ver.
    public sealed record FiltroDeEntregas(string Grupo, IReadOnlyList<Guid> AplicacaoIds, string? Busca);

    // Uma contagem por aba da tela.
    public sealed record ContagensDeEntregaDto(int Abertas, int Concluidas, int Canceladas, int Todas);

    public interface IListaDeEntregasQuery
    {
        Task<Result<PaginaDto<EntregaDaLista>>> ListarAsync(
            PaginacaoDto paginacao, FiltroDeEntregas filtro, string sub, bool ehMor, CancellationToken cancellationToken = default);

        // O `Grupo` do filtro é ignorado: conta todas as abas.
        Task<ContagensDeEntregaDto> ContarAsync(FiltroDeEntregas filtro, string sub, bool ehMor, CancellationToken cancellationToken = default);
    }

    public sealed record EtapaNaListaDto(string Etapa, string Estado);

    public sealed record FluxoNaListaDto(IdNomeDto Projeto, string Estado, string? Versao, IReadOnlyList<EtapaNaListaDto> Etapas);

    public sealed record EntregaNaListaDto(
        Guid Id, string? Nome, IdNomeDto Aplicacao, string Situacao, string Estado, string? VezDe, DateTime AtualizadaEm,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Liberacao,
        IReadOnlyList<string> Fatias, IReadOnlyList<FluxoNaListaDto> Fluxos);

    public sealed record ListarEntregasQuery(
        PaginacaoDto Paginacao, string? Grupo = null, IReadOnlyList<Guid>? AplicacaoIds = null, string? Busca = null)
        : IRequest<Result<PaginaDto<EntregaNaListaDto>>>;

    public sealed record ContarEntregasQuery(IReadOnlyList<Guid>? AplicacaoIds, string? Busca) : IRequest<Result<ContagensDeEntregaDto>>;

    // E1c: quem vê é quem tem papel na Aplicação (MOR: todas); o escopo é aplicado na consulta.
    public sealed class ListarEntregasHandler(IListaDeEntregasQuery query, IUsuarioAtual usuario)
        : IRequestHandler<ListarEntregasQuery, Result<PaginaDto<EntregaNaListaDto>>>,
          IRequestHandler<ContarEntregasQuery, Result<ContagensDeEntregaDto>>
    {
        public async Task<Result<ContagensDeEntregaDto>> Handle(ContarEntregasQuery request, CancellationToken cancellationToken)
        {
            var filtro = new FiltroDeEntregas(GruposDeEntrega.Todas, request.AplicacaoIds ?? [], request.Busca);
            return Result<ContagensDeEntregaDto>.Sucesso(await query.ContarAsync(filtro, usuario.Id, usuario.EhMor, cancellationToken));
        }

        public async Task<Result<PaginaDto<EntregaNaListaDto>>> Handle(ListarEntregasQuery request, CancellationToken cancellationToken)
        {
            var grupo = string.IsNullOrEmpty(request.Grupo) ? GruposDeEntrega.Abertas : request.Grupo;
            if (!GruposDeEntrega.Valido(grupo))
                return new Erro("entrega.grupo-invalido", "O grupo deve ser abertas, concluidas, canceladas ou todas.", TipoErro.Validation);

            var filtro = new FiltroDeEntregas(grupo, request.AplicacaoIds ?? [], request.Busca);
            var pagina = await query.ListarAsync(request.Paginacao, filtro, usuario.Id, usuario.EhMor, cancellationToken);
            if (!pagina.IsSuccess)
                return Result<PaginaDto<EntregaNaListaDto>>.Falha([.. pagina.Errors]);

            return Result<PaginaDto<EntregaNaListaDto>>.Sucesso(new PaginaDto<EntregaNaListaDto>
            {
                Itens = pagina.Value.Itens.Select(Item).ToList(),
                Pagina = pagina.Value.Pagina,
                TamanhoPagina = pagina.Value.TamanhoPagina,
                Total = pagina.Value.Total
            });
        }

        private static EntregaNaListaDto Item(EntregaDaLista lida)
        {
            var entrega = lida.Entrega;
            var projetos = lida.Projetos.ToDictionary(p => p.Id);
            // Abas da lista: a Encerrada com todos os Fluxos superados conta como cancelada. A Cancelada não tem estado calculado nem vez.
            var cancelada = entrega.Situacao == SituacaoEntrega.Cancelada;
            var estado = EstadoDaEntrega.Calcular(entrega.Fluxos);
            var situacao = entrega.Situacao == SituacaoEntrega.Aberta ? "aberta"
                : cancelada || estado.Estado == EstadoEntrega.Superada ? "cancelada"
                : "concluida";
            var vezDe = cancelada ? null : estado.VezDe;

            return new EntregaNaListaDto(
                entrega.PublicId,
                entrega.Nome,
                new IdNomeDto(lida.AplicacaoPublicId, lida.AplicacaoNome),
                situacao,
                cancelada ? "cancelada" : EnumKebab.Texto(estado.Estado),
                vezDe is null ? null : EnumKebab.Texto(vezDe.Value),
                entrega.Fluxos.SelectMany(f => f.Etapas).Select(e => e.AtualizadaEm)
                    .Append(entrega.LiberacaoDecididaEm ?? entrega.AbertaEm).Append(entrega.AbertaEm).Max(),
                null,
                entrega.Fluxos.SelectMany(f => f.Fatias).Select(f => f.CodigoFatia).Distinct().Order(StringComparer.Ordinal).ToList(),
                entrega.Fluxos.OrderBy(f => f.Id).Select(f => Fluxo(f, projetos.GetValueOrDefault(f.ProjetoId))).ToList());
        }

        private static FluxoNaListaDto Fluxo(FluxoEntity fluxo, ProjetoDoFluxo? projeto)
            => new(
                new IdNomeDto(projeto?.PublicId ?? Guid.Empty, projeto?.Nome ?? string.Empty),
                EnumKebab.Texto(EstadoDoFluxo.Calcular(fluxo, emFila: false).Estado),
                fluxo.Versao,
                fluxo.Etapas.OrderBy(e => e.Etapa).Select(e => new EtapaNaListaDto(EnumKebab.Texto(e.Etapa), EnumKebab.Texto(e.Estado))).ToList());
    }
}
