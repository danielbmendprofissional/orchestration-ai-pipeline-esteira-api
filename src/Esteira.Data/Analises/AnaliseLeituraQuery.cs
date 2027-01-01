using System.Linq.Expressions;
using Esteira.Application.Analises.Queries;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Common.Paginacao;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Analises
{
    // Leitura das Análises e Achados (EsteiraReadContext, sem tracking). Texto de terceiro sai como veio, sem log.
    public sealed class AnaliseLeituraQuery(EsteiraReadContext contexto, TimeProvider? relogio = null) : IAnaliseLeituraQuery
    {
        // E2b: ChaveDoTipo -> Exceção vigente (ativa, ValidaAte >= hoje UTC, Ambiente da Análise) da Aplicação da Análise.
        // Havendo mais de uma do mesmo tipo (renovação em curso), vale a de maior validade.
        private async Task<Dictionary<string, Guid>> CobertasDaAnaliseAsync(long analiseId, CancellationToken cancellationToken)
        {
            var origem = await (
                from an in contexto.Set<AnaliseEntity>()
                join f in contexto.Set<FluxoEntity>() on an.FluxoId equals f.Id
                join e in contexto.Set<EntregaEntity>() on f.EntregaId equals e.Id
                where an.Id == analiseId
                select new { an.Ambiente, e.AplicacaoId })
                .FirstOrDefaultAsync(cancellationToken);
            if (origem is null)
                return [];

            var hoje = DateOnly.FromDateTime((relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime);
            var vigentes = await contexto.Set<ExcecaoEntity>()
                .Where(x => x.AplicacaoId == origem.AplicacaoId && x.Estado == EstadoExcecao.Ativa && x.ValidaAte >= hoje)
                .ToListAsync(cancellationToken);
            return vigentes
                .Where(x => x.Vigente(hoje, origem.Ambiente))
                .GroupBy(x => x.ChaveDoTipo)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.ValidaAte).ThenByDescending(x => x.Id).First().PublicId);
        }

        public async Task<FluxoLocalizado?> LocalizarFluxoAsync(Guid entregaPublicId, Guid fluxoPublicId, CancellationToken cancellationToken = default)
        {
            var achado = await (
                from f in contexto.Set<FluxoEntity>()
                join e in contexto.Set<EntregaEntity>() on f.EntregaId equals e.Id
                where f.PublicId == fluxoPublicId && e.PublicId == entregaPublicId
                select new { e.AplicacaoId, FluxoId = f.Id })
                .FirstOrDefaultAsync(cancellationToken);
            return achado is null ? null : new FluxoLocalizado(achado.AplicacaoId, achado.FluxoId);
        }

        public async Task<AnalisesDaEtapaDto> AnalisesDaEtapaAsync(long fluxoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
        {
            var analises = contexto.Set<AnaliseEntity>().Where(a => a.FluxoId == fluxoId && a.Ambiente == ambiente);
            // O gate (Artefato) e o deploy (smoke, DAST) rodam em pipelines diferentes: cada escopo tem a sua última.
            var doArtefato = await analises.Where(a => a.Escopo == EscopoAnalise.Artefato)
                .MaxAsync(a => (long?)a.PipelineGitLabId, cancellationToken);
            var doDeploy = await analises.Where(a => a.Escopo == EscopoAnalise.Deploy)
                .MaxAsync(a => (long?)a.PipelineGitLabId, cancellationToken);
            // Deploy anterior ao último Artefato analisado é de uma tentativa passada.
            if (doDeploy < doArtefato)
                doDeploy = null;
            if (doArtefato is null && doDeploy is null)
                return new AnalisesDaEtapaDto(null, [], []);

            var itens = await analises
                .Where(a => (a.Escopo == EscopoAnalise.Artefato && a.PipelineGitLabId == doArtefato)
                    || (a.Escopo == EscopoAnalise.Deploy && a.PipelineGitLabId == doDeploy))
                .OrderBy(a => a.Escopo).ThenBy(a => a.Fonte).ThenBy(a => a.DestinoNome).ThenBy(a => a.Id)
                .Select(a => new
                {
                    a.Id, a.PublicId, a.HerdadaDe, a.Escopo, a.Fonte, a.Tipo, a.Veredito, a.DestinoNome, a.CustoUsd, a.RecebidaEm,
                    Critica = a.Achados.Count(x => x.Severidade == SeveridadeAchado.Critica),
                    Alta = a.Achados.Count(x => x.Severidade == SeveridadeAchado.Alta),
                    Media = a.Achados.Count(x => x.Severidade == SeveridadeAchado.Media),
                    Baixa = a.Achados.Count(x => x.Severidade == SeveridadeAchado.Baixa),
                    Info = a.Achados.Count(x => x.Severidade == SeveridadeAchado.Info)
                })
                .ToListAsync(cancellationToken);

            var gate = await UltimaDecisaoAsync(fluxoId, ambiente, MomentoDoGate.Gate, doArtefato, cancellationToken);
            var resultado = await UltimaDecisaoAsync(fluxoId, ambiente, MomentoDoGate.Resultado, doDeploy, cancellationToken);

            return new AnalisesDaEtapaDto(
                Juntar(gate, resultado),
                itens.Select(a => new AnaliseDaEtapaDto(
                    a.PublicId, EnumKebab.Texto(a.Escopo), a.Fonte, EnumKebab.Texto(a.Tipo), EnumKebab.Texto(a.Veredito),
                    a.DestinoNome, a.CustoUsd, a.RecebidaEm, new ContagemDaAnaliseDto(a.Critica, a.Alta, a.Media, a.Baixa, a.Info),
                    a.HerdadaDe is { } de ? EnumKebab.Texto(de) : null)).ToList(),
                await LiberadosAsync(itens.Select(a => a.Id).ToList(), cancellationToken));
        }

        private async Task<IReadOnlyList<LiberadoDto>> LiberadosAsync(List<long> analiseIds, CancellationToken cancellationToken)
        {
            // Todas as Análises são do mesmo Fluxo e Ambiente: as cobertas de uma valem para as outras.
            var cobertas = await CobertasDaAnaliseAsync(analiseIds[0], cancellationToken);
            if (cobertas.Count == 0)
                return [];

            var chaves = cobertas.Keys.ToList();
            var achados = await contexto.Set<AchadoEntity>()
                .Where(a => analiseIds.Contains(a.AnaliseId) && chaves.Contains(a.ChaveDoTipo) && a.Severidade != SeveridadeAchado.Info)
                .Select(a => new { a.ChaveDoTipo, a.Severidade, a.Titulo })
                .ToListAsync(cancellationToken);
            return achados
                .GroupBy(a => a.ChaveDoTipo)
                .Select(g => (g.Key, Pior: g.OrderByDescending(a => a.Severidade == SeveridadeAchado.Critica ? 4 : a.Severidade == SeveridadeAchado.Alta ? 3
                    : a.Severidade == SeveridadeAchado.Media ? 2 : 1).First(), Total: g.Count()))
                .OrderBy(x => x.Pior.Titulo, StringComparer.Ordinal)
                .Select(x => new LiberadoDto(cobertas[x.Key], EnumKebab.Texto(x.Pior.Severidade), x.Pior.Titulo, x.Total))
                .ToList();
        }

        private async Task<DecisaoDoGateEntity?> UltimaDecisaoAsync(
            long fluxoId, AmbienteDeploy ambiente, MomentoDoGate momento, long? pipeline, CancellationToken cancellationToken)
            => pipeline is null
                ? null
                : await contexto.Set<DecisaoDoGateEntity>()
                    .Where(d => d.FluxoId == fluxoId && d.Ambiente == ambiente && d.Momento == momento && d.PipelineGitLabId == pipeline)
                    .OrderByDescending(d => d.DecididaEm).ThenByDescending(d => d.Id)
                    .FirstOrDefaultAsync(cancellationToken);

        // Um só gate na tela: vale a decisão mais severa (empate: a do Artefato) e a contagem soma as duas, que avaliam Análises distintas.
        private static DecisaoDaEtapaDto? Juntar(DecisaoDoGateEntity? gate, DecisaoDoGateEntity? resultado)
        {
            var vale = gate is null || resultado?.Decisao > gate.Decisao ? resultado : gate;
            return vale is null
                ? null
                : new DecisaoDaEtapaDto(
                    EnumKebab.Texto(vale.Momento), EnumKebab.Texto(vale.Decisao), vale.Motivo,
                    new ContagemDto(
                        (gate?.Critica ?? 0) + (resultado?.Critica ?? 0), (gate?.Alta ?? 0) + (resultado?.Alta ?? 0),
                        (gate?.Media ?? 0) + (resultado?.Media ?? 0), (gate?.Baixa ?? 0) + (resultado?.Baixa ?? 0)),
                    vale.DecididaEm);
        }

        public async Task<long?> LocalizarAnaliseAsync(long fluxoId, Guid analisePublicId, CancellationToken cancellationToken = default)
            => await contexto.Set<AnaliseEntity>()
                .Where(a => a.FluxoId == fluxoId && a.PublicId == analisePublicId)
                .Select(a => (long?)a.Id)
                .FirstOrDefaultAsync(cancellationToken);

        public async Task<PaginaDto<AchadoDto>> ListarAchadosAsync(
            long analiseId, SeveridadeAchado? severidade, PaginacaoDto paginacao, CancellationToken cancellationToken = default)
        {
            var consulta = contexto.Set<AchadoEntity>().Where(a => a.AnaliseId == analiseId);
            if (severidade is not null)
                consulta = consulta.Where(a => a.Severidade == severidade);

            var total = await consulta.CountAsync(cancellationToken);
            var pular = (long)(paginacao.Pagina - 1) * paginacao.TamanhoPagina;
            IReadOnlyList<AchadoDto> itens = [];
            if (pular < total)
            {
                // Sem `sort`, o mais grave primeiro.
                var desc = string.Equals(paginacao.Sentido, "desc", StringComparison.OrdinalIgnoreCase);
                Expression<Func<AchadoEntity, int>> gravidade = a => a.Severidade == SeveridadeAchado.Critica ? 4
                    : a.Severidade == SeveridadeAchado.Alta ? 3
                    : a.Severidade == SeveridadeAchado.Media ? 2
                    : a.Severidade == SeveridadeAchado.Baixa ? 1 : 0;
                var ordenada = paginacao.Ordenacao?.ToLowerInvariant() switch
                {
                    "severidade" => desc ? consulta.OrderByDescending(gravidade) : consulta.OrderBy(gravidade),
                    "titulo" => desc ? consulta.OrderByDescending(a => a.Titulo) : consulta.OrderBy(a => a.Titulo),
                    "arquivo" => desc ? consulta.OrderByDescending(a => a.Arquivo) : consulta.OrderBy(a => a.Arquivo),
                    _ => consulta.OrderByDescending(gravidade),
                };
                var lidos = await ordenada
                    .ThenBy(a => a.Id)
                    .Skip((int)pular).Take(paginacao.TamanhoPagina)
                    .ToListAsync(cancellationToken);
                var cobertas = await CobertasDaAnaliseAsync(analiseId, cancellationToken);
                itens = lidos.Select(a => new AchadoDto(
                    EnumKebab.Texto(a.Severidade), a.Titulo, a.RegraId, a.Arquivo, a.Linha, a.Descricao,
                    a.ChaveDoTipo, cobertas.ContainsKey(a.ChaveDoTipo), cobertas.TryGetValue(a.ChaveDoTipo, out var excecao) ? excecao : null, a.Trecho)).ToList();
            }

            return new PaginaDto<AchadoDto> { Itens = itens, Pagina = paginacao.Pagina, TamanhoPagina = paginacao.TamanhoPagina, Total = total };
        }
    }
}
