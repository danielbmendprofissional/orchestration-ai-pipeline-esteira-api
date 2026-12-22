using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Tests.Entregas
{
    // E3c.1 (spec 16, critérios 21-23): pedido de hotfix, Fluxo sem Fatias, versão PATCH, encerramento sem Liberação.
    [Trait("Fatia", "E3c")]
    public class HotfixE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
        private readonly PessoaEntity _pessoa = Id(PessoaEntity.Criar("sub", "Fulana", "f@x.com", T0), 3);
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private PedidoDeHotfixEntity Pedido(string motivo = "Login quebrado")
            => Id(PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 42, motivo, ExecutorDoHotfix.Agente, _pessoa, T0).Value, 55);

        private EntregaEntity Hotfix(PedidoDeHotfixEntity? pedido = null)
        {
            var entrega = Id(EntregaEntity.AbrirHotfix(_aplicacao, _pessoa, _projeto, true, pedido ?? Pedido(), T0).Value, 20);
            Id(entrega.Fluxos[0], 30);
            return entrega;
        }

        private static void ConcluirProducao(FluxoEntity fluxo)
        {
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("E3c: pedido guarda Aplicação, Projeto, issue, motivo, executor, quem pediu e quando")]
        public void PedidoGuardaOsDados()
        {
            var p = Pedido("  Login quebrado ");

            (p.AplicacaoId, p.ProjetoId, p.IssueNumero, p.Motivo, p.Executor, p.PedidoPorPessoaId, p.PedidoEm)
                .Should().Be((7L, 10L, 42L, "Login quebrado", ExecutorDoHotfix.Agente, 3L, T0));
        }

        [Theory, DisplayName("E3c: motivo vazio, com quebra de linha ou acima de 200 é recusado")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("linha 1\nlinha 2")]
        [InlineData("linha 1\rlinha 2")]
        public void MotivoInvalido(string motivo)
        {
            var r = PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 42, motivo, ExecutorDoHotfix.Humano, _pessoa, T0);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("hotfix.motivo-invalido");
        }

        [Fact, DisplayName("E3c: motivo aceita 200 e recusa 201 caracteres")]
        public void LimiteDoMotivo()
        {
            PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 1, new string('a', 200), ExecutorDoHotfix.Humano, _pessoa, T0).IsSuccess.Should().BeTrue();
            PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 1, new string('a', 201), ExecutorDoHotfix.Humano, _pessoa, T0).IsSuccess.Should().BeFalse();
        }

        [Fact, DisplayName("E3c: pedido de Projeto de outra Aplicação é recusado")]
        public void ProjetoDeOutraAplicacao()
        {
            var alheio = Id(ProjetoEntity.Criar(8, 102, "g/x", "x", Stack.Dotnet), 11);

            PedidoDeHotfixEntity.Criar(_aplicacao, alheio, 42, "m", ExecutorDoHotfix.Humano, _pessoa, T0)
                .Errors.Should().ContainSingle().Which.Code.Should().Be("hotfix.projeto-invalido");
        }

        [Fact, DisplayName("E3c: a Entrega de hotfix nasce com um Fluxo PATCH sem Fatias, do pedido, com o motivo cortado em 80")]
        public void AbreSemFatias()
        {
            var entrega = Hotfix(Pedido(new string('m', 120)));

            entrega.Tipo.Should().Be(TipoEntrega.Hotfix);
            entrega.PedidoDeHotfixId.Should().Be(55);
            entrega.Nome.Should().Be(new string('m', 80));
            var fluxo = entrega.Fluxos.Should().ContainSingle().Subject;
            fluxo.TipoMudanca.Should().Be(TipoMudanca.Patch);
            fluxo.Fatias.Should().BeEmpty();
            fluxo.Etapas.Should().HaveCount(4);
        }

        [Fact, DisplayName("E3c: hotfix exige o Projeto do pedido e o qa habilitado")]
        public void AberturaDoHotfixRecusada()
        {
            var outro = Id(ProjetoEntity.Criar(7, 102, "g/x", "x", Stack.Dotnet), 11);

            EntregaEntity.AbrirHotfix(_aplicacao, _pessoa, outro, true, Pedido(), T0)
                .Errors.Should().ContainSingle().Which.Code.Should().Be("hotfix.projeto-invalido");
            EntregaEntity.AbrirHotfix(_aplicacao, _pessoa, _projeto, false, Pedido(), T0)
                .Errors.Should().ContainSingle().Which.Code.Should().Be("ambiente.desabilitado");
        }

        [Fact, DisplayName("E3c: a Entrega normal continua exigindo Fatias e não aceita PATCH")]
        public void NormalExigeFatias()
        {
            EntregaEntity.Abrir(_aplicacao, _pessoa, [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [])], T0)
                .Errors.Should().ContainSingle().Which.Code.Should().Be("entrega.sem-fatias");
            EntregaEntity.Abrir(_aplicacao, _pessoa, [new FluxoDaEntrega(_projeto, true, TipoMudanca.Patch, [new FatiaDaEntrega("B2", false)])], T0)
                .Errors.Should().ContainSingle().Which.Code.Should().Be("fluxo.tipo-invalido");

            var normal = EntregaEntity.Abrir(_aplicacao, _pessoa, [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value;
            (normal.Tipo, normal.PedidoDeHotfixId, normal.OcupaPedidoDeHotfix).Should().Be((TipoEntrega.Normal, (long?)null, false));
        }

        [Theory, DisplayName("21: a versão do hotfix soma 1 no Z da maior publicada")]
        [InlineData("1.4.2", "1.4.3")]
        [InlineData("2.0.0", "2.0.1")]
        [InlineData(null, "1.0.0")]
        public void VersaoPatch(string? maior, string esperada)
            => VersaoPublicada.Proxima(TipoMudanca.Patch, maior is null ? null : VersaoPublicada.Criar(maior).Value).ToString()
                .Should().Be(esperada);

        [Fact, DisplayName("21: o tipo do Fluxo de hotfix não muda e PATCH não se escolhe num Fluxo normal")]
        public void TipoPatchTravado()
        {
            var fluxo = Hotfix().Fluxos[0];
            fluxo.TipoTravado.Should().BeTrue();
            fluxo.AlterarTipoDaMudanca(TipoMudanca.Minor).Errors.Should().ContainSingle().Which.Code.Should().Be("fluxo.tipo-travado");

            var normal = EntregaEntity.Abrir(_aplicacao, _pessoa, [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value.Fluxos[0];
            normal.AlterarTipoDaMudanca(TipoMudanca.Patch).Errors.Should().ContainSingle().Which.Code.Should().Be("fluxo.tipo-invalido");
            normal.TipoMudanca.Should().Be(TipoMudanca.Minor);
        }

        [Fact, DisplayName("22: produção concluída encerra o hotfix como concluído, sem Liberação")]
        public void EncerraSemLiberacao()
        {
            var entrega = Hotfix();
            entrega.EncerrarSeConcluida([]).Should().BeFalse();

            ConcluirProducao(entrega.Fluxos[0]);

            entrega.Estado.Estado.Should().Be(EstadoEntrega.Concluida);
            entrega.Estado.VezDe.Should().BeNull();
            entrega.EstadoComLiberacao([]).Estado.Should().Be(EstadoEntrega.Concluida);
            entrega.PodeDecidirLiberacao().IsSuccess.Should().BeFalse();
            entrega.EncerrarSeConcluida([]).Should().BeTrue();
            entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
            entrega.LiberacaoDecididaEm.Should().BeNull();
            entrega.OcupaPedidoDeHotfix.Should().BeTrue("a concluída não devolve o pedido");
        }

        [Fact, DisplayName("22: a Entrega normal publicada continua esperando a Liberação")]
        public void NormalEsperaLiberacao()
        {
            var normal = EntregaEntity.Abrir(_aplicacao, _pessoa, [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value;
            ConcluirProducao(normal.Fluxos[0]);

            normal.EstadoComLiberacao([]).Estado.Should().Be(EstadoEntrega.PublicadaAguardandoLiberacao);
            normal.EncerrarSeConcluida([]).Should().BeFalse();
        }

        [Fact, DisplayName("23: hotfix cancelado devolve o pedido")]
        public void CanceladoDevolveOPedido()
        {
            var entrega = Hotfix();
            entrega.OcupaPedidoDeHotfix.Should().BeTrue();

            entrega.Fluxos[0].Cancelar(DestinoDoCodigo.Absorver, "motivo do cancelamento", "sub", "Fulana", T0).IsSuccess.Should().BeTrue();
            entrega.EncerrarSeCancelada().Should().BeTrue();

            entrega.OcupaPedidoDeHotfix.Should().BeFalse();
        }

        [Fact, DisplayName("23: hotfix superado devolve o pedido")]
        public void SuperadoDevolveOPedido()
        {
            var entrega = Hotfix();

            entrega.Fluxos[0].Superar(31, T0.AddHours(1)).IsSuccess.Should().BeTrue();
            entrega.EncerrarSeSuperada().Should().BeTrue();

            entrega.SuperadaEm.Should().Be(T0.AddHours(1));
            entrega.OcupaPedidoDeHotfix.Should().BeFalse();
        }

        [Theory, DisplayName("E3c: a Ação do bot aceita o pedido no lugar da Fatia, com chave própria")]
        [InlineData(TipoAcaoBot.Aprovar, "aprovar", null)]
        [InlineData(TipoAcaoBot.Reprovar, "reprovar", "não")]
        [InlineData(TipoAcaoBot.Reabrir, "reabrir", null)]
        public void AcaoDoPedido(TipoAcaoBot tipo, string nome, string? comentario)
        {
            var acao = AcaoBotEntity.CriarDeHotfix(7, 55, 10, 9, tipo, 0, 3, comentario, T0).Value;

            (acao.PedidoDeHotfixId, acao.FatiaCodigo, acao.FluxoId, acao.MrIid).Should().Be((55L, (string)null!, (long?)null, 9L));
            acao.ChaveIdempotencia.Should().Be($"7:hotfix-55:{nome}:10:9:0");
        }

        [Fact, DisplayName("E3c: Ação de hotfix exige comentário ao reprovar e recusa tipo que não é de MR do hotfix")]
        public void AcaoDoPedidoRecusada()
        {
            AcaoBotEntity.CriarDeHotfix(7, 55, 10, 9, TipoAcaoBot.Reprovar, 0, 3, null, T0)
                .Errors.Should().ContainSingle().Which.Code.Should().Be("fatia.comentario-invalido");
            var promover = () => AcaoBotEntity.CriarDeHotfix(7, 55, 10, 9, TipoAcaoBot.Promover, 0, 3, null, T0);
            promover.Should().Throw<ArgumentException>();
        }
    }
}
