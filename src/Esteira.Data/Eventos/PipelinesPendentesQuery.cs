using Esteira.Application.Eventos;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Eventos
{
    public sealed class PipelinesPendentesQuery(EsteiraReadContext contexto) : IPipelinesPendentesQuery
    {
        public async Task<IReadOnlyList<PipelinePendente>> ListarAsync(CancellationToken cancellationToken = default)
        {
            var projetos = from p in contexto.Set<ProjetoEntity>()
                           join a in contexto.Set<AplicacaoEntity>() on p.AplicacaoId equals a.Id
                           where p.Ativo
                           select new { p.Id, p.Caminho, p.ProjetoGitLabId, a.GrupoGitLabCaminho };

            var etapas = await (from e in contexto.Set<EtapaFluxoEntity>()
                                join f in contexto.Set<FluxoEntity>() on e.FluxoId equals f.Id
                                join p in projetos on f.ProjetoId equals p.Id
                                where e.Estado == EstadoEtapa.Executando && e.PipelineGitLabId != null
                                select new PipelinePendente(p.Caminho, p.GrupoGitLabCaminho, p.ProjetoGitLabId, e.PipelineGitLabId!.Value))
                .ToListAsync(cancellationToken);

            var limiteDoRegistro = DateTime.UtcNow.AddDays(-7);
            var acoes = await (from a in contexto.Set<AcaoBotEntity>()
                               join p in projetos on a.ProjetoId equals p.Id
                               where a.PipelineId != null && (a.Estado == EstadoAcaoBot.Executando
                                       || (a.CodigoErro == AcaoBotEntity.ResultadoNaoRegistrado && a.AtualizadaEm > limiteDoRegistro))
                                   && (a.Tipo == TipoAcaoBot.Liberar || a.Tipo == TipoAcaoBot.AplicarFlags || a.Tipo == TipoAcaoBot.Reverter)
                               select new PipelinePendente(p.Caminho, p.GrupoGitLabCaminho, p.ProjetoGitLabId, a.PipelineId!.Value,
                                   a.CodigoErro == AcaoBotEntity.ResultadoNaoRegistrado))
                .ToListAsync(cancellationToken);

            // O resultado do rótulo fica no Fluxo, não no estado da Ação.
            var rotulos = await (from a in contexto.Set<AcaoBotEntity>()
                                 join f in contexto.Set<FluxoEntity>() on a.FluxoId equals f.Id
                                 join p in projetos on a.ProjetoId equals p.Id
                                 where a.PipelineId != null && a.Tipo == TipoAcaoBot.Rotular && a.Estado != EstadoAcaoBot.Falhou
                                     && f.RotuladoEm == null && f.RotuloFalhouEm == null
                                 select new PipelinePendente(p.Caminho, p.GrupoGitLabCaminho, p.ProjetoGitLabId, a.PipelineId!.Value))
                .ToListAsync(cancellationToken);

            // Disparadas pelo bot e ainda sem esteira-abrir: se falharem antes dele, só a pipeline da Ação diz.
            var semAbertura = await (from a in contexto.Set<AcaoBotEntity>()
                                     join f in contexto.Set<FluxoEntity>() on a.FluxoId equals f.Id
                                     join e in contexto.Set<EtapaFluxoEntity>() on f.Id equals e.FluxoId
                                     join p in projetos on a.ProjetoId equals p.Id
                                     where a.PipelineId != null && a.Estado == EstadoAcaoBot.Confirmada
                                         && (a.Tipo == TipoAcaoBot.DispararFluxo || a.Tipo == TipoAcaoBot.Promover)
                                         && f.CanceladoEm == null && f.SuperadoEm == null
                                         && ((a.Ambiente == AmbienteDeploy.Qa && e.Etapa == EtapaDoFluxo.Qa)
                                             || (a.Ambiente == AmbienteDeploy.Hml && e.Etapa == EtapaDoFluxo.Hml)
                                             || (a.Ambiente == AmbienteDeploy.Producao && e.Etapa == EtapaDoFluxo.Prd))
                                         && (e.Estado == EstadoEtapa.NaoIniciado
                                             || (e.Estado == EstadoEtapa.AguardandoAprovacao && e.Etapa == EtapaDoFluxo.Prd && e.ConfirmadaEm != null))
                                     select new PipelinePendente(p.Caminho, p.GrupoGitLabCaminho, p.ProjetoGitLabId, a.PipelineId!.Value))
                .ToListAsync(cancellationToken);

            return [.. etapas.Concat(acoes).Concat(rotulos).Concat(semAbertura).Distinct()];
        }
    }
}
