using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6 review (critério 7): só o Fluxo MAIS RECENTE do Projeto em produção (prd concluida, vivo, não revertido) pode ser revertido.
    [Trait("Fatia", "E6")]
    public class FluxoMaisRecenteDoRollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static FluxoEntity Fluxo(long id, string prd = "success", long projetoId = 10)
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = projetoId;
            var f = EntregaEntity.Abrir(App, Quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
            f.Id = id;
            f.RegistrarSha(new string('a', 40));
            if (prd != "nenhum")
            {
                var etapa = f.Etapa(EtapaDoFluxo.Prd);
                etapa.IniciarExecucao(1, T0.AddMinutes(1));
                etapa.AplicarStatusDaPipeline(prd, T0.AddMinutes(2));
            }
            return f;
        }

        [Fact, DisplayName("7: Fluxo mais recente em produção do Projeto pode ser revertido")]
        public void MaisRecentePode()
        {
            var antigo = Fluxo(1);
            var recente = Fluxo(2);

            RegrasDoRollback.PodeReverterNoProjeto(recente, [antigo, recente, Fluxo(3, projetoId: 99)]).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("7: Fluxo publicado que não é o mais recente: 409 rollback.fluxo-invalido")]
        public void NaoMaisRecente()
        {
            var antigo = Fluxo(1);
            var recente = Fluxo(2);

            var r = RegrasDoRollback.PodeReverterNoProjeto(antigo, [antigo, recente]);

            (r.IsSuccess, r.Errors[0].Code).Should().Be((false, "rollback.fluxo-invalido"));
        }

        [Fact, DisplayName("7: Fluxo posterior revertido, superado, cancelado, de outro Projeto ou sem prd concluida não impede")]
        public void PosterioresInelegiveisNaoImpedem()
        {
            var alvo = Fluxo(1);
            var revertido = Fluxo(2);
            revertido.RegistrarReversao(5, T0);
            var superado = Fluxo(3);
            superado.Superar(50, T0);
            var cancelado = Fluxo(4, "nenhum");
            cancelado.Cancelar(DestinoDoCodigo.Absorver, "motivo qualquer", "s", "n", T0);

            RegrasDoRollback.PodeReverterNoProjeto(alvo, [alvo, revertido, superado, cancelado, Fluxo(5, "nenhum"), Fluxo(6, projetoId: 99)]).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("7: a regra do PodeReverter segue valendo (prd em execução: fluxo-invalido)")]
        public void RegraBaseSegueValendo()
        {
            var fluxo = Fluxo(1, "running");

            RegrasDoRollback.PodeReverterNoProjeto(fluxo, [fluxo]).Errors[0].Code.Should().Be("rollback.fluxo-invalido");
        }
    }
}
