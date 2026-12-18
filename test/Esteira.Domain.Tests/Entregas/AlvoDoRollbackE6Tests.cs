using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6.1 (critério 7): o alvo do Rollback é o SHA do Fluxo mais recente do mesmo Projeto com a prd concluida e não revertido,
    // anterior ao que está sendo revertido.
    [Trait("Fatia", "E6")]
    public class AlvoDoRollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static string Sha(char c) => new(c, 40);

        private static FluxoEntity Fluxo(long id, char sha, string prd = "success", long projetoId = 10)
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = projetoId;
            var f = EntregaEntity.Abrir(App, Quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
            f.Id = id;
            f.RegistrarSha(Sha(sha));
            if (prd != "nenhum")
            {
                var etapa = f.Etapa(EtapaDoFluxo.Prd);
                etapa.IniciarExecucao(1, T0.AddMinutes(1));
                etapa.AplicarStatusDaPipeline(prd, T0.AddMinutes(2));
            }
            return f;
        }

        [Fact, DisplayName("7: escolhe o SHA do Fluxo mais recente com a prd concluida, anterior ao revertido")]
        public void EscolheOMaisRecenteAnterior()
        {
            var alvo = Fluxo(1, 'a');
            var maisRecente = Fluxo(2, 'b');
            var revertido = Fluxo(3, 'c');
            var posterior = Fluxo(4, 'd');

            var r = RegrasDoRollback.EscolherAlvo(revertido, [alvo, maisRecente, revertido, posterior]);

            r.IsSuccess.Should().BeTrue();
            (r.Value.FluxoId, r.Value.Sha).Should().Be((2L, Sha('b')));
        }

        [Fact, DisplayName("7: pula Fluxo revertido, Fluxo de outro Projeto, prd não concluida, Superado e cancelado")]
        public void PulaOsInelegiveis()
        {
            var bom = Fluxo(1, 'a');
            var revertidoAntes = Fluxo(2, 'b');
            revertidoAntes.RegistrarReversao(5, T0);
            var outroProjeto = Fluxo(3, 'c', projetoId: 99);
            var prdFalhou = Fluxo(4, 'd', "failed");
            var superado = Fluxo(5, 'e');
            superado.Superar(50, T0);
            var cancelado = Fluxo(6, 'f', "nenhum");
            cancelado.Cancelar(DestinoDoCodigo.Absorver, "motivo qualquer", "s", "n", T0);
            var revertido = Fluxo(7, 'g');

            var r = RegrasDoRollback.EscolherAlvo(revertido, [bom, revertidoAntes, outroProjeto, prdFalhou, superado, cancelado, revertido]);

            r.Value.FluxoId.Should().Be(1);
        }

        [Fact, DisplayName("7: sem Fluxo anterior elegível, 409 rollback.sem-versao-anterior")]
        public void SemAlvo()
        {
            var revertido = Fluxo(3, 'c');

            var r = RegrasDoRollback.EscolherAlvo(revertido, [revertido, Fluxo(4, 'd')]);

            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.sem-versao-anterior", Esteira.Domain.Common.Resultados.TipoErro.Conflict));
        }

        [Fact, DisplayName("7: Fluxo com a prd falhou pode ser revertido (deploy pela metade)")]
        public void PrdFalhouPodeReverter()
        {
            var alvo = Fluxo(1, 'a');
            var revertido = Fluxo(2, 'b', "failed");

            RegrasDoRollback.EscolherAlvo(revertido, [alvo, revertido]).Value.FluxoId.Should().Be(1);
        }

        [Theory, DisplayName("7: Fluxo que não está em produção, 409 rollback.fluxo-invalido")]
        [InlineData("nenhum")]
        [InlineData("running")]
        public void FluxoForaDaProducao(string prd)
        {
            var alvo = Fluxo(1, 'a');
            var fluxo = Fluxo(2, 'b', prd);

            var r = RegrasDoRollback.EscolherAlvo(fluxo, [alvo, fluxo]);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.fluxo-invalido", Esteira.Domain.Common.Resultados.TipoErro.Conflict));
        }

        [Fact, DisplayName("7: Fluxo já revertido, 409 rollback.fluxo-invalido")]
        public void JaRevertido()
        {
            var alvo = Fluxo(1, 'a');
            var fluxo = Fluxo(2, 'b');
            fluxo.RegistrarReversao(5, T0);

            RegrasDoRollback.EscolherAlvo(fluxo, [alvo, fluxo]).Errors[0].Code.Should().Be("rollback.fluxo-invalido");
        }

        [Fact, DisplayName("RegistrarReversao grava RevertidoEm e o rollback uma vez só (mantém o primeiro)")]
        public void RegistrarReversaoUmaVez()
        {
            var fluxo = Fluxo(2, 'b');

            fluxo.RegistrarReversao(5, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            fluxo.RegistrarReversao(6, T0.AddMinutes(9)).IsSuccess.Should().BeFalse();

            (fluxo.Revertido, fluxo.RevertidoEm, fluxo.RevertidoPorRollbackId).Should().Be((true, (DateTime?)T0.AddMinutes(3), (long?)5));
        }
    }
}
