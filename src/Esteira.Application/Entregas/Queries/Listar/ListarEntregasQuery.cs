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
    // A Entrega da página (com Fluxos, Fatias e Etapas) e os nomes que o item precisa; mais o que o estado usa, lido em lote para a página:
    // os Fluxos em fila, os rollbacks dos Projetos e as Liberações da Entrega.
    public sealed record EntregaDaLista(
        EntregaEntity Entrega, Guid AplicacaoPublicId, string AplicacaoNome, IReadOnlyList<ProjetoDoFluxo> Projetos,
        IReadOnlyCollection<long>? FluxosEmFila = null, IReadOnlyList<RollbackDoProjetoEntity>? Rollbacks = null,
        IReadOnlyList<LiberacaoDaFatiaEntity>? Liberacoes = null, IReadOnlyList<FlagDoAmbienteEntity>? Flags = null);

    // As abas da lista, pela situação gravada: a Encerrada com todos os Fluxos superados conta em `canceladas`.
    public static class GruposDeEntrega
    {
        public const string Abertas = "abertas", Concluidas = "concluidas", Canceladas = "canceladas", Todas = "todas",
            // Recortes que cruzam as abas de situação: teve rollback; é hotfix.
            Rollback = "rollback", Hotfix = "hotfix";

        public static bool Valido(string grupo) => grupo is Abertas or Concluidas or Canceladas or Todas or Rollback or Hotfix;
    }

    // AplicacaoIds vazio = sem filtro. O filtro só restringe o que o papel já deixa ver.
    public sealed record FiltroDeEntregas(string Grupo, IReadOnlyList<Guid> AplicacaoIds, string? Busca);

    // Uma contagem por aba da tela.
    // `Rollback` só com Features:E6 e `Hotfix` só com Features:E3c (omitidos desligadas).
    public sealed record ContagensDeEntregaDto(int Abertas, int Concluidas, int Canceladas, int Todas,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Rollback = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Hotfix = null);

    public interface IListaDeEntregasQuery
    {
        Task<Result<PaginaDto<EntregaDaLista>>> ListarAsync(
            PaginacaoDto paginacao, FiltroDeEntregas filtro, string sub, bool ehMor, CancellationToken cancellationToken = default);

        // O `Grupo` do filtro é ignorado: conta todas as abas.
        Task<ContagensDeEntregaDto> ContarAsync(FiltroDeEntregas filtro, string sub, bool ehMor, CancellationToken cancellationToken = default);
    }

    public sealed record EtapaNaListaDto(string Etapa, string Estado);

    public sealed record FluxoNaListaDto(IdNomeDto Projeto, string Estado, string? Versao, IReadOnlyList<EtapaNaListaDto> Etapas, bool Cancelado);

    public sealed record EntregaNaListaDto(
        Guid Id, string? Nome, IdNomeDto Aplicacao, string Situacao, string Estado, string? VezDe, DateTime AtualizadaEm,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Liberacao,
        IReadOnlyList<string> Fatias, IReadOnlyList<FluxoNaListaDto> Fluxos, string Tipo = "normal",
        // A Entrega concluída com o flag de uma Fatia em execução em produção: `ligando`, `desligando` ou `falha`.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Flag = null);

    public sealed record ListarEntregasQuery(
        PaginacaoDto Paginacao, string? Grupo = null, IReadOnlyList<Guid>? AplicacaoIds = null, string? Busca = null)
        : IRequest<Result<PaginaDto<EntregaNaListaDto>>>;

    public sealed record ContarEntregasQuery(IReadOnlyList<Guid>? AplicacaoIds, string? Busca) : IRequest<Result<ContagensDeEntregaDto>>;

    // E1c: quem vê é quem tem papel na Aplicação (MOR: todas); o escopo é aplicado na consulta.
    public sealed class ListarEntregasHandler(IListaDeEntregasQuery query, IUsuarioAtual usuario, IOpcoesDaOrquestracao? orquestracao = null)
        : IRequestHandler<ListarEntregasQuery, Result<PaginaDto<EntregaNaListaDto>>>,
          IRequestHandler<ContarEntregasQuery, Result<ContagensDeEntregaDto>>
    {
        public async Task<Result<ContagensDeEntregaDto>> Handle(ContarEntregasQuery request, CancellationToken cancellationToken)
        {
            if (BuscaInvalida(request.Busca) is { } erro)
                return erro;

            var filtro = new FiltroDeEntregas(GruposDeEntrega.Todas, request.AplicacaoIds ?? [], request.Busca);
            var contagens = await query.ContarAsync(filtro, usuario.Id, usuario.EhMor, cancellationToken);
            return Result<ContagensDeEntregaDto>.Sucesso(contagens with
            {
                Rollback = EstadoNaLeitura.De(orquestracao).E6 ? contagens.Rollback : null,
                Hotfix = orquestracao?.E3cLigada == true ? contagens.Hotfix : null
            });
        }

        public async Task<Result<PaginaDto<EntregaNaListaDto>>> Handle(ListarEntregasQuery request, CancellationToken cancellationToken)
        {
            var grupo = string.IsNullOrEmpty(request.Grupo) ? GruposDeEntrega.Abertas : request.Grupo;
            if (!GruposDeEntrega.Valido(grupo))
                return new Erro("entrega.grupo-invalido", "O grupo deve ser abertas, concluidas, canceladas, rollback, hotfix ou todas.", TipoErro.Validation);

            if (BuscaInvalida(request.Busca) is { } erro)
                return erro;

            var filtro = new FiltroDeEntregas(grupo, request.AplicacaoIds ?? [], request.Busca);
            var pagina = await query.ListarAsync(request.Paginacao, filtro, usuario.Id, usuario.EhMor, cancellationToken);
            if (!pagina.IsSuccess)
                return Result<PaginaDto<EntregaNaListaDto>>.Falha([.. pagina.Errors]);

            var regra = EstadoNaLeitura.De(orquestracao);
            return Result<PaginaDto<EntregaNaListaDto>>.Sucesso(new PaginaDto<EntregaNaListaDto>
            {
                Itens = pagina.Value.Itens.Select(lida => Item(lida, regra)).ToList(),
                Pagina = pagina.Value.Pagina,
                TamanhoPagina = pagina.Value.TamanhoPagina,
                Total = pagina.Value.Total
            });
        }

        // O PostgreSQL recusa o byte 0x00 em texto: sem isto o pedido vira 500.
        private static Erro? BuscaInvalida(string? busca)
            => busca?.Contains('\0') == true ? new Erro("entrega.busca-invalida", "A busca tem um caractere inválido.", TipoErro.Validation) : null;

        private static EntregaNaListaDto Item(EntregaDaLista lida, EstadoNaLeitura regra)
        {
            var entrega = lida.Entrega;
            var projetos = lida.Projetos.ToDictionary(p => p.Id);
            // Abas da lista: a Encerrada com todos os Fluxos superados conta como cancelada. A Cancelada não tem estado calculado nem vez.
            var cancelada = entrega.Situacao == SituacaoEntrega.Cancelada;
            var rollbacks = lida.Rollbacks ?? [];
            var liberacoes = lida.Liberacoes ?? [];
            var emFila = lida.FluxosEmFila ?? [];
            var estado = regra.DaEntrega(entrega, rollbacks, liberacoes);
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
                // E3c: o hotfix não tem Liberação.
                regra.E7 && entrega.Tipo != TipoEntrega.Hotfix ? Liberacao(entrega, liberacoes) : null,
                entrega.Fluxos.SelectMany(f => f.Fatias).Select(f => f.CodigoFatia).Distinct().Order(StringComparer.Ordinal).ToList(),
                entrega.Fluxos.OrderBy(f => f.Id)
                    .Select(f => Fluxo(f, projetos.GetValueOrDefault(f.ProjetoId), regra.DoFluxo(f, emFila.Contains(f.Id), rollbacks), regra.E6 && f.Cancelado)).ToList(),
                EnumKebab.Texto(entrega.Tipo),
                entrega.Situacao == SituacaoEntrega.Encerrada ? Flag(liberacoes, lida.Flags ?? []) : null);
        }

        private static string? Flag(IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes, IReadOnlyList<FlagDoAmbienteEntity> flags)
        {
            var dela = liberacoes.Where(l => l.Estado != EstadoLiberacao.Excluida).ToList();
            var emCurso = flags.Where(f => dela.Any(l => l.CodigoFatia == f.CodigoFatia)).ToList();
            if (emCurso.Any(f => f.Estado == EstadoDoFlag.Falhou) || dela.Any(l => l.Estado == EstadoLiberacao.FalhaAoLiberar))
                return "falha";
            if (emCurso.Any(f => f.Estado == EstadoDoFlag.Aplicando && f.Ligado) || dela.Any(l => l.Estado == EstadoLiberacao.Liberando))
                return "ligando";
            return emCurso.Any(f => f.Estado == EstadoDoFlag.Aplicando) ? "desligando" : null;
        }

        // Resumo das Liberações das Fatias da Entrega: a falha primeiro, depois o que está sendo aplicado e o que aguarda. `liberada` só com
        // todas as Fatias dos Fluxos vivos já com Liberação (antes da produção a Fatia não tem linha). Excluída não conta.
        private static string Liberacao(EntregaEntity entrega, IReadOnlyList<LiberacaoDaFatiaEntity> liberacoes)
        {
            var estados = liberacoes.Select(l => l.Estado).Where(e => e != EstadoLiberacao.Excluida).ToHashSet();
            if (estados.Contains(EstadoLiberacao.FalhaAoLiberar))
                return "falha";
            if (estados.Contains(EstadoLiberacao.Liberando))
                return "liberando";
            if (estados.Contains(EstadoLiberacao.Aguardando) || estados.Contains(EstadoLiberacao.LiberadaEmParte))
                return "aguardando";

            var comLiberacao = liberacoes.Select(l => l.CodigoFatia).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var todas = entrega.Fluxos.Where(f => f.Vivo).SelectMany(f => f.Fatias).All(f => comLiberacao.Contains(f.CodigoFatia));
            return estados.Count > 0 && todas ? "liberada" : "nao-iniciada";
        }

        private static FluxoNaListaDto Fluxo(FluxoEntity fluxo, ProjetoDoFluxo? projeto, EstadoDoFluxo estado, bool cancelado)
            => new(
                new IdNomeDto(projeto?.PublicId ?? Guid.Empty, projeto?.Nome ?? string.Empty),
                EnumKebab.Texto(estado.Estado),
                fluxo.Versao,
                EtapasNaLeitura.Visiveis(fluxo, projeto).Select(e => new EtapaNaListaDto(EnumKebab.Texto(e.Etapa), EnumKebab.Texto(e.Estado))).ToList(),
                cancelado);
    }
}
