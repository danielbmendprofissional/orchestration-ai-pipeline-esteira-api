using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Domain.Tests.Entregas
{
    // E6.1 (spec 11, "Dados"): RollbackDoProjeto, CancelamentoDeFatia, ComContract e a Ação Reverter.
    [Trait("Fatia", "E6")]
    public class RollbackDoProjetoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private const string Motivo = "versão com problema em produção";
        private static readonly string Sha = new('a', 40);

        private static RollbackDoProjetoEntity Pedido(bool ignorar = false, string? motivoContract = null)
            => RollbackDoProjetoEntity.Pedir(1, 2, 3, 4, Sha, Motivo, "sub", "Fulano", T0, ignorar, motivoContract).Value;

        [Fact, DisplayName("Pedir grava o pedido em estado pedido, aberto, tentativa 1")]
        public void PedirGrava()
        {
            var r = Pedido();

            (r.ProjetoId, r.EntregaId, r.FluxoRevertidoId, r.FluxoAlvoId, r.ShaAlvo, r.Motivo).Should().Be((1L, 2L, 3L, 4L, Sha, Motivo));
            (r.PedidoPorSub, r.PedidoPorNome, r.PedidoEm, r.Estado, r.Tentativa).Should().Be(("sub", "Fulano", T0, EstadoDoRollback.Pedido, 1));
            (r.Aberto, r.ContractIgnorado, r.EncerradoEm).Should().Be((true, false, (DateTime?)null));
        }

        [Theory, DisplayName("Motivo fora de 10 a 2000 caracteres: rollback.motivo-invalido")]
        [InlineData("curto")]
        [InlineData("")]
        public void MotivoInvalido(string motivo)
        {
            var r = RollbackDoProjetoEntity.Pedir(1, 2, 3, 4, Sha, motivo, "sub", "n", T0);

            r.Errors[0].Code.Should().Be("rollback.motivo-invalido");
        }

        [Fact, DisplayName("SHA alvo inválido: rollback.sha-invalido")]
        public void ShaInvalido()
        {
            RollbackDoProjetoEntity.Pedir(1, 2, 3, 4, "abc", Motivo, "sub", "n", T0).Errors[0].Code.Should().Be("rollback.sha-invalido");
        }

        [Fact, DisplayName("ignorar contract exige motivo próprio (10 a 2000); registra ContractIgnorado e MotivoContract")]
        public void IgnorarContract()
        {
            RollbackDoProjetoEntity.Pedir(1, 2, 3, 4, Sha, Motivo, "sub", "n", T0, true, null).Errors[0].Code.Should().Be("rollback.motivo-contract-invalido");

            var r = Pedido(true, "MOR assume o risco do contract");
            (r.ContractIgnorado, r.MotivoContract).Should().Be((true, "MOR assume o risco do contract"));
        }

        [Fact, DisplayName("pedido -> executando -> concluido; concluido é idempotente")]
        public void CicloFeliz()
        {
            var r = Pedido();

            r.Iniciar(T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            r.Concluir(T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            r.Concluir(T0.AddMinutes(3)).IsSuccess.Should().BeTrue();

            (r.Estado, r.ConcluidoEm, r.Aberto).Should().Be((EstadoDoRollback.Concluido, (DateTime?)T0.AddMinutes(2), true));
        }

        [Fact, DisplayName("success tardio com o rollback já falhou conclui (a produção foi revertida)")]
        public void SuccessTardioConclui()
        {
            var r = Pedido();
            r.Iniciar(T0.AddMinutes(1));
            r.Falhar(T0.AddMinutes(2));

            r.Concluir(T0.AddMinutes(3)).IsSuccess.Should().BeTrue();

            (r.Estado, r.ConcluidoEm).Should().Be((EstadoDoRollback.Concluido, (DateTime?)T0.AddMinutes(3)));
        }

        [Fact, DisplayName("falhou: o Projeto continua em rollback (aberto); Reexecutar sobe a tentativa e volta a pedido")]
        public void FalhaEReexecucao()
        {
            var r = Pedido();
            r.Iniciar(T0);
            r.Falhar(T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            (r.Estado, r.Aberto).Should().Be((EstadoDoRollback.Falhou, true));

            r.Reexecutar().IsSuccess.Should().BeTrue();
            (r.Estado, r.Tentativa).Should().Be((EstadoDoRollback.Pedido, 2));
        }

        [Fact, DisplayName("Reexecutar só com o rollback falhou")]
        public void ReexecutarSoFalhou()
        {
            Pedido().Reexecutar().Errors[0].Code.Should().Be("rollback.transicao-invalida");
        }

        [Fact, DisplayName("transição fora da tabela é recusada (pedido não conclui direto)")]
        public void TransicaoInvalida()
        {
            Pedido().Concluir(T0).Errors[0].Code.Should().Be("rollback.transicao-invalida");
        }

        [Fact, DisplayName("Encerrar grava EncerradoEm e a correção só com o rollback concluido; depois não está mais aberto")]
        public void Encerrar()
        {
            var r = Pedido();
            r.Encerrar(9, T0).IsSuccess.Should().BeFalse();

            r.Iniciar(T0);
            r.Concluir(T0);
            r.Encerrar(9, T0.AddHours(1)).IsSuccess.Should().BeTrue();

            (r.Aberto, r.EncerradoEm, r.EncerradoPorFluxoId).Should().Be((false, (DateTime?)T0.AddHours(1), (long?)9));
        }

        [Fact, DisplayName("ProximoDaCadeia liga o rollback seguinte (voltar a Entrega)")]
        public void Cadeia()
        {
            var r = Pedido();

            r.LigarProximoDaCadeia(77);

            r.ProximoDaCadeiaId.Should().Be(77);
        }

        [Fact, DisplayName("CancelamentoDeFatia: reverter fica aberto, absorver é só rastro")]
        public void CancelamentoDeFatia()
        {
            var reverter = CancelamentoDeFatiaEntity.Criar(1, "b2", 5, DestinoDoCodigo.Reverter, Motivo, "s", "n", T0).Value;
            var absorver = CancelamentoDeFatiaEntity.Criar(1, "B2", 6, DestinoDoCodigo.Absorver, Motivo, "s", "n", T0).Value;

            (reverter.CodigoFatia, reverter.Aberto, absorver.Aberto).Should().Be(("B2", true, false));
        }

        [Fact, DisplayName("CancelamentoDeFatia: motivo inválido recusa")]
        public void CancelamentoDeFatiaMotivo()
        {
            CancelamentoDeFatiaEntity.Criar(1, "B2", 5, DestinoDoCodigo.Reverter, "x", "s", "n", T0).Errors[0].Code.Should().Be("cancelamento.motivo-invalido");
        }

        [Fact, DisplayName("20: a Fatia do Fluxo guarda ComContract (padrão false)")]
        public void ComContract()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
            var pessoa = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            var fatias = new[] { new FatiaDaEntrega("B2", true, ComContract: true), new FatiaDaEntrega("B3", false) };

            var fluxo = EntregaEntity.Abrir(app, pessoa, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, fatias)], T0).Value.Fluxos[0];

            fluxo.Fatias.Select(f => (f.CodigoFatia, f.ComContract)).Should().Equal(("B2", true), ("B3", false));
        }

        [Fact, DisplayName("Ação Reverter: chave <app>:<fluxo>:reverter:<ambiente>:<tentativa>, carrega ShaAlvo e Motivo")]
        public void AcaoReverter()
        {
            var acao = AcaoBotEntity.CriarDeFluxo(1, 2, 3, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 2, 9, T0, Motivo, shaAlvo: Sha).Value;

            (acao.ChaveIdempotencia, acao.ShaAlvo, acao.Comentario, acao.Tipo).Should().Be(("1:3:reverter:producao:2", Sha, Motivo, TipoAcaoBot.Reverter));
        }
    }
}
