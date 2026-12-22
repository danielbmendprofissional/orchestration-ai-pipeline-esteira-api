using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E3c.6 (spec 16, critério 20): quem pediu o hotfix não aprova o QA nem o HML; o MOR aprova como autoaprovação, com motivo.
    [Trait("Fatia", "E3c")]
    public class HotfixAprovacaoE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static EtapaFluxoEntity QaAguardando(EtapaDoFluxo etapa)
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
            var pedido = Id(PedidoDeHotfixEntity.Criar(aplicacao, projeto, 42, "Login quebrado", ExecutorDoHotfix.Agente, abriu, T0).Value, 55);
            var fluxo = EntregaEntity.AbrirHotfix(aplicacao, abriu, projeto, true, pedido, T0).Value.Fluxos[0];
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(1, T0.AddMinutes(1));
            qa.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
            if (etapa == EtapaDoFluxo.Hml)
            {
                qa.Aprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), 3, false, null, T0.AddMinutes(3));
                fluxo.AplicarAprovacao(T0.AddMinutes(4));
                var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
                hml.IniciarExecucao(2, T0.AddMinutes(5));
                hml.AplicarStatusDaPipeline("success", T0.AddMinutes(6));
                return hml;
            }
            return qa;
        }

        private static readonly PessoaEntity QuemPediu = Id(PessoaEntity.Criar("sub-pediu", "Quem Pediu", "p@x.com", T0), 4);

        [Theory, DisplayName("20: quem pediu o hotfix (não MOR) não aprova o QA nem o HML")]
        [InlineData(EtapaDoFluxo.Qa)]
        [InlineData(EtapaDoFluxo.Hml)]
        public void QuemPediuNaoAprova(EtapaDoFluxo alvo)
        {
            var etapa = QaAguardando(alvo);

            var r = etapa.Aprovar(QuemPediu, 3, false, null, T0.AddHours(1), quemPediuId: 4);

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("hotfix.quem-pediu-nao-aprova");
            r.Errors.Single().Type.Should().Be(TipoErro.Forbidden);
            etapa.Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Fact, DisplayName("20: MOR que pediu aprova como autoaprovação, com motivo")]
        public void MorQuePediuAutoaprova()
        {
            var etapa = QaAguardando(EtapaDoFluxo.Qa);

            etapa.Aprovar(QuemPediu, 3, true, null, T0.AddHours(1), quemPediuId: 4).Errors.Single().Code.Should().Be("aprovacao.corpo-invalido");

            etapa.Aprovar(QuemPediu, 3, true, "aprovado pelo MOR do pedido", T0.AddHours(1), quemPediuId: 4).IsSuccess.Should().BeTrue();
            etapa.Autoaprovacao.Should().BeTrue();
            etapa.Estado.Should().Be(EstadoEtapa.Concluido);
        }

        [Fact, DisplayName("20: outra pessoa aprova o hotfix normalmente; reprovar não tem a restrição")]
        public void OutraPessoaAprova()
        {
            var outra = Id(PessoaEntity.Criar("sub-o", "Outra", "o@x.com", T0), 5);

            QaAguardando(EtapaDoFluxo.Qa).Aprovar(outra, 3, false, null, T0.AddHours(1), quemPediuId: 4).IsSuccess.Should().BeTrue();
            QaAguardando(EtapaDoFluxo.Qa).Reprovar(QuemPediu, "reprovado por quem pediu", T0.AddHours(1)).IsSuccess.Should().BeTrue();
        }
    }
}
