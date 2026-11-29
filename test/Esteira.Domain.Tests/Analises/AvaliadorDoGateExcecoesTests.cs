using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Domain.Tests.Analises
{
    // E2b (spec 04-excecoes.md, critérios 6 e 7): o AvaliadorDoGate não muda; com o conjunto real de cobertas ele desconta só elas.
    [Trait("Fatia", "E2b")]
    public class AvaliadorDoGateExcecoesTests
    {
        private static readonly DateTime T0 = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

        private static AnaliseEntity Analise(AmbienteDeploy ambiente, params (SeveridadeAchado Sev, string Regra)[] achados)
            => AnaliseEntity.Criar(1, ambiente, EscopoAnalise.Deploy, "d", "opengrep", TipoAnalise.Ferramenta, VereditoAnalise.Reprovado, null, 1, T0,
                achados.Select(a => new NovoAchado(a.Sev, "t", a.Regra, null, null, null)).ToList()).Value;

        private static PoliticaSeveridadeEntity Politica(AmbientePolitica ambiente)
            => PoliticaSeveridadeEntity.Criar(1, ambiente, 0, 0, null, null, ModoPolitica.Bloqueia).Value;

        [Fact, DisplayName("Cobertas cobrem todos os excedentes: liberado, contagem depois das Exceções zerada (6)")]
        public void CobertasLiberam()
        {
            var analise = Analise(AmbienteDeploy.Qa, (SeveridadeAchado.Critica, "r1"), (SeveridadeAchado.Alta, "r2"));
            IReadOnlySet<string> cobertas = new HashSet<string> { "opengrep:r1", "opengrep:r2" };

            var r = AvaliadorDoGate.Avaliar([analise], Politica(AmbientePolitica.Qa), cobertas, MomentoDoGate.Resultado);

            (r.Decisao, r.Contagem).Should().Be((DecisaoGate.Liberado, new ContagemDeSeveridade(0, 0, 0, 0)));
        }

        [Fact, DisplayName("Chave coberta de outro tipo não desconta: continua bloqueando (7)")]
        public void OutraChaveNaoDesconta()
        {
            var analise = Analise(AmbienteDeploy.Qa, (SeveridadeAchado.Critica, "r1"));
            IReadOnlySet<string> cobertas = new HashSet<string> { "opengrep:outra" };

            var r = AvaliadorDoGate.Avaliar([analise], Politica(AmbientePolitica.Qa), cobertas, MomentoDoGate.Resultado);

            (r.Decisao, r.Motivo).Should().Be((DecisaoGate.Bloqueado, "resultado.bloqueado"));
        }

        [Fact, DisplayName("info coberta ou não nunca entra na contagem (6)")]
        public void InfoForaDaContagem()
        {
            var analise = Analise(AmbienteDeploy.Qa, (SeveridadeAchado.Info, "r1"), (SeveridadeAchado.Alta, "r2"));
            IReadOnlySet<string> cobertas = new HashSet<string> { "opengrep:r2" };

            var r = AvaliadorDoGate.Avaliar([analise], Politica(AmbientePolitica.Qa), cobertas, MomentoDoGate.Resultado);

            (r.Decisao, r.Contagem).Should().Be((DecisaoGate.Liberado, new ContagemDeSeveridade(0, 0, 0, 0)));
        }

        [Fact, DisplayName("Gate em production (Atalho): desconta só as vigentes, o resto bloqueia (7)")]
        public void AtalhoDescontaSoAsVigentes()
        {
            var analise = Analise(AmbienteDeploy.Producao, (SeveridadeAchado.Critica, "r1"), (SeveridadeAchado.Alta, "r2"));
            IReadOnlySet<string> vigentes = new HashSet<string> { "opengrep:r1" };

            var r = AvaliadorDoGate.Avaliar([analise], Politica(AmbientePolitica.Producao), vigentes, MomentoDoGate.Gate);

            (r.Decisao, r.Motivo).Should().Be((DecisaoGate.Bloqueado, "gate.bloqueado"));
            r.Contagem.Should().Be(new ContagemDeSeveridade(0, 1, 0, 0));
        }
    }
}
