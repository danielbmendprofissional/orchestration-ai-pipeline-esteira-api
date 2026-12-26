using Esteira.Application.Aguardando;
using Esteira.Application.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Aguardando
{
    // Para corrigir (pessoal, nem o MOR vê o dos outros): o gate bloqueou uma Etapa, ou uma Etapa foi reprovada, numa Entrega aberta
    // por quem lê. Um item por Entrega e Etapa; some quando a Etapa sai do estado (reexecução, atalho, nova aprovação).
    public sealed class FonteParaCorrigir(EsteiraReadContext contexto) : IFonteDeItens
    {
        public async Task<IReadOnlyList<CandidatoDeItem>> ListarAsync(ContextoDaCaixa caixa, CancellationToken cancellationToken = default)
        {
            var apps = await AplicacoesDaCaixa.IdsAsync(contexto, caixa, cancellationToken);
            if (apps.Count == 0)
                return [];

            var pessoaId = await contexto.Set<PessoaEntity>().Where(p => p.Sub == caixa.Sub).Select(p => (long?)p.Id).FirstOrDefaultAsync(cancellationToken);
            if (pessoaId is null)
                return [];

            var ids = apps.Keys.ToList();
            var entregas = await contexto.Set<EntregaEntity>()
                .Include(e => e.Fluxos).ThenInclude(f => f.Etapas)
                .AsSingleQuery() // X8: um retrato só; dividida, uma gravação no meio deixa Fluxo sem Etapas
                .Where(e => ids.Contains(e.AplicacaoId) && e.Situacao == SituacaoEntrega.Aberta && e.AbertaPorPessoaId == pessoaId
                    && e.Fluxos.Any(f => f.Etapas.Any(x => x.Estado == EstadoEtapa.Bloqueada || x.Estado == EstadoEtapa.Reprovada)))
                .ToListAsync(cancellationToken);
            if (entregas.Count == 0)
                return [];

            var projetoIds = entregas.SelectMany(e => e.Fluxos).Select(f => f.ProjetoId).Distinct().ToList();
            var projetos = await contexto.Set<ProjetoEntity>().Where(p => projetoIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Nome }).ToDictionaryAsync(p => p.Id, p => p.Nome, cancellationToken);

            var candidatos = new List<CandidatoDeItem>();
            foreach (var entrega in entregas)
            {
                foreach (var etapa in new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml, EtapaDoFluxo.Prd })
                {
                    foreach (var estado in new[] { EstadoEtapa.Bloqueada, EstadoEtapa.Reprovada })
                    {
                        var fluxos = entrega.Fluxos.Where(f => f.Operavel && f.Etapa(etapa).Estado == estado).ToList();
                        if (fluxos.Count > 0)
                            candidatos.Add(Montar(entrega, etapa, estado, fluxos, apps[entrega.AplicacaoId], projetos, caixa.Sub));
                    }
                }
            }

            return candidatos;
        }

        private static CandidatoDeItem Montar(
            EntregaEntity entrega, EtapaDoFluxo etapa, EstadoEtapa estado, List<FluxoEntity> fluxos, Guid aplicacao, Dictionary<long, string> projetos, string sub)
        {
            var bloqueada = estado == EstadoEtapa.Bloqueada;
            var sigla = etapa switch { EtapaDoFluxo.Qa => "QA", EtapaDoFluxo.Hml => "HML", _ => "produção" };
            var nomes = fluxos.Select(f => projetos.GetValueOrDefault(f.ProjetoId, "Projeto")).ToList();
            var fatias = fluxos.SelectMany(f => f.Fatias).Select(f => f.CodigoFatia).Distinct().Order(StringComparer.Ordinal).ToList();

            return new CandidatoDeItem(
                SecaoDaCaixa.ParaCorrigir, bloqueada ? "corrigir-gate" : "corrigir-reprovada", entrega.PublicId.ToString(),
                etapa switch { EtapaDoFluxo.Qa => "qa", EtapaDoFluxo.Hml => "hml", _ => "prd" }, aplicacao,
                bloqueada ? $"O gate bloqueou {sigla}" : $"{sigla} reprovada", entrega.Nome ?? "Entrega",
                $"{string.Join(", ", nomes)}{(fatias.Count > 0 ? $" · Fatias {string.Join(", ", fatias)}" : string.Empty)}",
                [.. nomes.Select(n => $"{n}: {sigla} {(bloqueada ? "bloqueada pelo gate" : "reprovada")}")],
                fluxos.Select(f => f.Etapa(etapa).AtualizadaEm).Min(), PapelAplicacao.Membro, OperacaoAplicacao.Ver, [], sub,
                (_, leitor) => new VereditoDoLeitor(leitor == sub, false));
        }
    }
}
