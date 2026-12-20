using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6 (revisão): "mais recente" e "anterior" do Rollback seguem a ORDEM DE PUBLICAÇÃO (fim da prd; empate -> Id), não o Id do Fluxo.
    [Trait("Fatia", "E6")]
    public class OrdemDePublicacaoDoRollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static FluxoEntity Fluxo(long id, int publicouEmMinutos)
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = 10;
            var f = EntregaEntity.Abrir(App, Quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value.Fluxos[0];
            f.Id = id;
            f.RegistrarSha(new string(id.ToString()[0], 40));
            var etapa = f.Etapa(EtapaDoFluxo.Prd);
            etapa.IniciarExecucao(1, T0.AddMinutes(1));
            etapa.AplicarStatusDaPipeline("success", T0.AddMinutes(publicouEmMinutos));
            return f;
        }

        [Fact, DisplayName("Fluxo 5 publica depois do 6: o mais recente é o 5 (o 6 não pode ser revertido) e o alvo do rollback do 5 é o 6")]
        public void MaisRecenteEhOUltimoPublicado()
        {
            var seis = Fluxo(6, 10);
            var cinco = Fluxo(5, 20);
            IEnumerable<FluxoEntity> todos = [cinco, seis];

            RegrasDoRollback.PodeReverterNoProjeto(cinco, todos).IsSuccess.Should().BeTrue();
            var do6 = RegrasDoRollback.PodeReverterNoProjeto(seis, todos);
            (do6.IsSuccess, do6.Errors[0].Code).Should().Be((false, "rollback.fluxo-invalido"));

            var alvo = RegrasDoRollback.EscolherAlvo(cinco, todos);
            alvo.IsSuccess.Should().BeTrue();
            alvo.Value.FluxoId.Should().Be(6);
        }

        [Fact, DisplayName("Empate na hora da publicação desempata pelo Id")]
        public void EmpatePeloId()
        {
            var tres = Fluxo(3, 10);
            var quatro = Fluxo(4, 10);

            RegrasDoRollback.PodeReverterNoProjeto(quatro, [tres, quatro]).IsSuccess.Should().BeTrue();
            RegrasDoRollback.PodeReverterNoProjeto(tres, [tres, quatro]).IsSuccess.Should().BeFalse();
            RegrasDoRollback.EscolherAlvo(quatro, [tres, quatro]).Value.FluxoId.Should().Be(3);
        }
    }
}
