using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E7.1 (critério 2, spec 09, "Dados"): estados publicada-aguardando-liberacao e concluida, calculados, nunca gravados.
    [Trait("Fatia", "E7")]
    public class EstadoDaEntregaE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Pessoa = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static EntregaEntity Entrega()
        {
            var itens = new[] { 1, 2 }.Select(i =>
                new FluxoDaEntrega(ProjetoEntity.Criar(0, 100 + i, $"g/p{i}", $"p{i}", Stack.Dotnet), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])).ToList();
            return EntregaEntity.Abrir(App, Pessoa, itens, T0).Value;
        }

        private static void Concluir(FluxoEntity f)
        {
            var prd = f.Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(1, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            prd.AplicarStatusDaPipeline("success", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
        }

        private static EntregaEntity Publicada()
        {
            var e = Entrega();
            e.Fluxos.ToList().ForEach(Concluir);
            return e;
        }

        private static EstadoDaEntrega Com(EntregaEntity e, params EstadoLiberacao[] selecionadas)
            => e.EstadoComLiberacao(selecionadas);

        [Fact, DisplayName("2: todos os Fluxos com prd concluida e Liberação não decidida -> publicada-aguardando-liberacao, vez do Aprovador de negócio")]
        public void PublicadaAguardandoLiberacao()
        {
            var estado = Com(Publicada());

            (estado.Estado, estado.VezDe).Should().Be((EstadoEntrega.PublicadaAguardandoLiberacao, VezDe.AprovadorDeNegocio));
        }

        [Fact, DisplayName("2: Fluxo vivo com a prd ainda não concluida mantém em-andamento")]
        public void PrdPendente()
        {
            var e = Entrega();
            Concluir(e.Fluxos[0]);

            var estado = Com(e);
            (estado.Estado, estado.VezDe).Should().Be((EstadoEntrega.EmAndamento, null));
        }

        [Fact, DisplayName("2: Fluxo Superado não conta (só os vivos precisam ter a prd concluida)")]
        public void SuperadoNaoConta()
        {
            var e = Entrega();
            Concluir(e.Fluxos[0]);
            e.Fluxos[1].Superar(e.Fluxos[0].Id + 99, T0);

            Com(e).Estado.Should().Be(EstadoEntrega.PublicadaAguardandoLiberacao);
        }

        [Fact, DisplayName("E7 desligada (sem contexto de Liberação) o estado é o da E5: em-andamento")]
        public void SemE7()
            => Publicada().Estado.Estado.Should().Be(EstadoEntrega.EmAndamento);

        [Fact, DisplayName("decidida e nenhuma selecionada liberando/falha -> concluida (inclusive seleção vazia)")]
        public void Concluida()
        {
            var e = Publicada();
            e.RegistrarDecisaoDeLiberacao("sub-negocio", T0.AddHours(1)).IsSuccess.Should().BeTrue();

            Com(e).Should().Be(new EstadoDaEntrega(EstadoEntrega.Concluida, null));
            Com(e, EstadoLiberacao.Liberada, EstadoLiberacao.Liberada).Estado.Should().Be(EstadoEntrega.Concluida);
        }

        [Fact, DisplayName("decidida com selecionada liberando -> em-andamento; com falha-ao-liberar -> bloqueada-ou-falha (a falha prevalece)")]
        public void LiberandoEFalha()
        {
            var e = Publicada();
            e.RegistrarDecisaoDeLiberacao("sub-negocio", T0.AddHours(1));

            Com(e, EstadoLiberacao.Liberando, EstadoLiberacao.Liberada).Estado.Should().Be(EstadoEntrega.EmAndamento);
            Com(e, EstadoLiberacao.Liberando, EstadoLiberacao.FalhaAoLiberar).Estado.Should().Be(EstadoEntrega.BloqueadaOuFalha);
        }

        [Fact, DisplayName("A Liberação é decidida uma vez: a segunda decisão é recusada e não muda os dados")]
        public void DecisaoUmaVez()
        {
            var e = Publicada();
            e.RegistrarDecisaoDeLiberacao("sub-a", T0.AddHours(1)).IsSuccess.Should().BeTrue();

            var segunda = e.RegistrarDecisaoDeLiberacao("sub-b", T0.AddHours(2));

            segunda.Errors.Single().Code.Should().Be("liberacao.ja-decidida");
            (e.LiberacaoDecididaEm, e.LiberacaoDecididaPorSub).Should().Be((T0.AddHours(1), "sub-a"));
        }

        [Fact, DisplayName("Entrega que ainda não está publicada não aceita decisão de Liberação")]
        public void DecisaoSoDepoisDePublicada()
        {
            var e = Entrega();

            e.RegistrarDecisaoDeLiberacao("sub", T0).Errors.Single().Code.Should().Be("liberacao.entrega-nao-publicada");
            e.LiberacaoDecididaEm.Should().BeNull();
        }
    }

    // E7.1: NotaDeEntrega.TravadaEm, preenchida uma vez e que nunca volta.
    [Trait("Fatia", "E7")]
    public class NotaTravadaE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        [Fact, DisplayName("Nota nasce sem TravadaEm; Travar grava uma vez e mantém a primeira data")]
        public void Travar()
        {
            var n = NotaDeEntregaEntity.Criar(7, "B2", "t", "x", T0).Value;
            n.TravadaEm.Should().BeNull();

            n.Travar(T0.AddHours(1)).IsSuccess.Should().BeTrue();
            n.Travar(T0.AddHours(2)).IsSuccess.Should().BeTrue();

            n.TravadaEm.Should().Be(T0.AddHours(1));
        }
    }

    // E7.1 (critério 3, parte de domínio): feature_flags de produção com o estado do banco.
    [Trait("Fatia", "E7")]
    public class FeatureFlagsDeProducaoE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        private static FluxoEntity Fluxo(params (string Codigo, bool ComFlag)[] fatias)
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var pessoa = PessoaEntity.Criar("sub", "F", "f@x.com", T0);
            return EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, fatias.Select(f => new FatiaDaEntrega(f.Codigo, f.ComFlag)).ToList())], T0).Value.Fluxos[0];
        }

        [Fact, DisplayName("3: produção devolve o estado completo do Projeto (true/false das linhas) e as Fatias do Fluxo sem linha como false")]
        public void EstadoCompleto()
        {
            var fluxo = Fluxo(("B3", true), ("B4", true));

            var valor = fluxo.FeatureFlags(AmbienteDeploy.Producao,
                [new FlagDeProducao("B2", true), new FlagDeProducao("B3", false)]);

            valor.Should().Be("B2=true,B3=false,B4=false");
        }

        [Fact, DisplayName("3: Fatia do Fluxo que já tem linha ligada continua true (deploy novo não desliga o que foi liberado)")]
        public void NaoDesligaLiberada()
            => Fluxo(("B2", true)).FeatureFlags(AmbienteDeploy.Producao, [new FlagDeProducao("B2", true)]).Should().Be("B2=true");

        [Fact, DisplayName("3: Fatia sem flag do Fluxo e sem linha não aparece; sem linhas nenhuma, igual à E5")]
        public void SemFlagNaoAparece()
        {
            var fluxo = Fluxo(("B2", true), ("B5", false));

            fluxo.FeatureFlags(AmbienteDeploy.Producao, []).Should().Be("B2=false").And.Be(fluxo.FeatureFlags(AmbienteDeploy.Producao));
        }

        [Fact, DisplayName("3: qa e hml seguem derivados do Fluxo (tudo true), ignorando o banco")]
        public void QaEHmlIgnoramBanco()
            => Fluxo(("B2", true)).FeatureFlags(AmbienteDeploy.Qa, [new FlagDeProducao("B9", false)]).Should().Be("B2=true");
    }
}
