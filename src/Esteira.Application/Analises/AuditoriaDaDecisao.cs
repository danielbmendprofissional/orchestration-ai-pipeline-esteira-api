using Esteira.Application.Common.Extensions;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Analises
{
    // A decisão de segurança entra na trilha (X1): quem (a pipeline), quando e por quê (a contagem por severidade).
    internal static class AuditoriaDaDecisao
    {
        public static void Registrar(IAuditoria? auditoria, long aplicacaoId, EtapaFluxoEntity etapa, AvaliacaoDoGate avaliacao,
            long pipelineId, string verboAprovado, string verboBloqueio, bool bloqueou)
        {
            var c = avaliacao.Contagem;
            var reprovado = avaliacao.Decisao == DecisaoGate.Bloqueado;
            var verbo = !reprovado ? verboAprovado : bloqueou ? verboBloqueio : "reprovou sem bloquear, em";
            auditoria?.Registrar("EtapaFluxo", etapa.PublicId, AcaoAuditoria.Alterou, null,
                new { decisao = EnumKebab.Texto(avaliacao.Decisao), critica = c.Critica, alta = c.Alta, media = c.Media, baixa = c.Baixa },
                new DadosDoRegistro(aplicacaoId, CategoriaAuditoria.Publicacao, OrigemAuditoria.Pipeline,
                    UsuarioNome: $"pipeline #{pipelineId}", Verbo: verbo, ObjetoCodigo: EnumKebab.Texto(etapa.Etapa),
                    Motivo: avaliacao.Decisao == DecisaoGate.Liberado ? null : $"Crítica {c.Critica}, alta {c.Alta}, média {c.Media}, baixa {c.Baixa}."));
        }
    }
}
