using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Queries;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Tests.Entregas
{
    // Ambiente que o Projeto não tem não aparece: nem como "pulado".
    [Trait("Fatia", "E4")]
    public class EtapasNaLeituraTests
    {
        private static readonly DateTime T0 = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);
        private static readonly ProjetoDoFluxo ComHml = new(1, Guid.NewGuid(), "api", "g/api");
        private static readonly ProjetoDoFluxo SemHml = ComHml with { HmlDesligado = true };

        private static FluxoEntity Fluxo()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var pessoa = PessoaEntity.Criar("sub", "Quem", "a@x.com", T0);
            var itens = new[] { new FluxoDaEntrega(ProjetoEntity.Criar(0, 101, "g/p1", "p1", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]) };
            return EntregaEntity.Abrir(app, pessoa, itens, T0).Value.Fluxos[0];
        }

        private static IEnumerable<EtapaDoFluxo> Visiveis(FluxoEntity f, ProjetoDoFluxo p)
            => EtapasNaLeitura.Visiveis(f, p).Select(e => e.Etapa);

        [Fact, DisplayName("Projeto com HML mostra a Etapa; sem HML, ela não aparece nem antes de o Fluxo chegar lá")]
        public void SemHmlNaoAparece()
        {
            var f = Fluxo();

            Visiveis(f, ComHml).Should().Contain(EtapaDoFluxo.Hml);
            Visiveis(f, SemHml).Should().NotContain(EtapaDoFluxo.Hml).And.Contain([EtapaDoFluxo.Qa, EtapaDoFluxo.Prd]);
        }

        [Fact, DisplayName("Pulada pela Esteira por HML desligado não aparece, mesmo que o HML seja ligado depois")]
        public void PuladaPeloCadastroNaoAparece()
        {
            var f = Fluxo();
            f.Etapa(EtapaDoFluxo.Hml).Pular("Esteira", EtapasNaLeitura.MotivoDoHmlDesligado, T0);

            Visiveis(f, ComHml).Should().NotContain(EtapaDoFluxo.Hml);
        }

        [Fact, DisplayName("Pulada pelo Atalho aparece quando o Projeto tem HML")]
        public void PuladaPeloAtalhoAparece()
        {
            var f = Fluxo();
            f.Etapa(EtapaDoFluxo.Hml).Pular("Carla", "falha no extrato em produção", T0);

            Visiveis(f, ComHml).Should().Contain(EtapaDoFluxo.Hml);
            Visiveis(f, SemHml).Should().NotContain(EtapaDoFluxo.Hml);
        }

        [Fact, DisplayName("HML que já rodou fica no histórico mesmo desligado depois")]
        public void HmlQueRodouFica()
        {
            var f = Fluxo();
            f.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(1, T0);

            Visiveis(f, SemHml).Should().Contain(EtapaDoFluxo.Hml);
        }
    }
}
