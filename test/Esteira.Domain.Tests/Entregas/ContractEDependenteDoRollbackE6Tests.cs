using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6.3 (critérios 6, 8, 9): `contract` invalida o rollback e o dependente ligado trava a reversão; a Liberação e o flag voltam.
    [Trait("Fatia", "E6")]
    public class ContractEDependenteDoRollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static FluxoEntity Fluxo(long id, char sha, bool contract = false, string prd = "success", long projetoId = 10, string codigo = "B2")
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = projetoId;
            var f = EntregaEntity.Abrir(App, Quem,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega(codigo, true, contract)])], T0).Value.Fluxos[0];
            f.Id = id;
            f.RegistrarSha(new string(sha, 40));
            var etapa = f.Etapa(EtapaDoFluxo.Prd);
            etapa.IniciarExecucao(1, T0.AddMinutes(1));
            etapa.AplicarStatusDaPipeline(prd, T0.AddMinutes(2));
            return f;
        }

        private static Result Contract(FluxoEntity revertido, params FluxoEntity[] todos)
        {
            var alvo = RegrasDoRollback.EscolherAlvo(revertido, todos).Value;
            return RegrasDoRollback.ConferirContract(revertido, alvo, todos);
        }

        [Fact, DisplayName("8: sem Fatia com contract no revertido, no alvo nem entre eles, segue")]
        public void SemContractSegue()
        {
            var alvo = Fluxo(1, 'a');
            var revertido = Fluxo(2, 'b');

            Contract(revertido, alvo, revertido).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("8: o Fluxo revertido tem Fatia ComContract: 409 rollback.contract-aplicado citando Fatia e Fluxo")]
        public void RevertidoComContract()
        {
            var alvo = Fluxo(1, 'a');
            var revertido = Fluxo(2, 'b', contract: true, codigo: "C9");

            var r = Contract(revertido, alvo, revertido);

            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.contract-aplicado", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("C9").And.Contain(revertido.PublicId.ToString());
        }

        [Fact, DisplayName("8: o alvo tem Fatia ComContract: 409 rollback.contract-aplicado")]
        public void AlvoComContract()
        {
            var alvo = Fluxo(1, 'a', contract: true);
            var revertido = Fluxo(2, 'b');

            var r = Contract(revertido, alvo, revertido);

            r.Errors[0].Code.Should().Be("rollback.contract-aplicado");
            r.Errors[0].Message.Should().Contain(alvo.PublicId.ToString());
        }

        [Fact, DisplayName("8: Fluxo publicado com contract entre o alvo e o atual: 409 citando esse Fluxo")]
        public void ContractNoMeio()
        {
            var alvo = Fluxo(1, 'a');
            var meio = Fluxo(2, 'b', contract: true, codigo: "D1");
            var revertido = Fluxo(3, 'c');

            var r = Contract(revertido, alvo, meio, revertido);

            r.Errors[0].Code.Should().Be("rollback.contract-aplicado");
            r.Errors[0].Message.Should().Contain("D1").And.Contain(meio.PublicId.ToString());
        }

        [Fact, DisplayName("8: contract em Fluxo posterior ao revertido, de outro Projeto ou nunca publicado não bloqueia")]
        public void ContractForaDoIntervaloNaoBloqueia()
        {
            var alvo = Fluxo(1, 'a');
            var meioNaoPublicado = Fluxo(2, 'b', contract: true, prd: "failed");
            var outroProjeto = Fluxo(3, 'c', contract: true, projetoId: 99);
            var revertido = Fluxo(4, 'd');
            var posterior = Fluxo(5, 'e', contract: true);

            Contract(revertido, alvo, meioNaoPublicado, outroProjeto, revertido, posterior).IsSuccess.Should().BeTrue();
        }

        private static readonly (long ProjetoId, long DependeDeProjetoId)[] FrontDependeDaApi = [(11, 10)];

        private static string Nome(long id) => id == 10 ? "api" : "web";

        [Fact, DisplayName("9: a Fatia da API está ligada no front que depende dela: 409 rollback.dependente-ligado")]
        public void DependenteLigadoTrava()
        {
            var api = Fluxo(1, 'a', projetoId: 10);

            var r = RegrasDoRollback.ConferirDependenteLigado(api, new HashSet<long> { 10 }, FrontDependeDaApi, (p, c) => p == 11 && c == "B2", Nome);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.dependente-ligado", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("B2").And.Contain("web").And.Contain("api");
        }

        [Fact, DisplayName("9: o dependente desligado, ou revertido na mesma decisão, não trava")]
        public void DependenteDesligadoOuRevertidoJuntoNaoTrava()
        {
            var api = Fluxo(1, 'a', projetoId: 10);

            RegrasDoRollback.ConferirDependenteLigado(api, new HashSet<long> { 10 }, FrontDependeDaApi, (_, _) => false, Nome).IsSuccess.Should().BeTrue();
            RegrasDoRollback.ConferirDependenteLigado(api, new HashSet<long> { 10, 11 }, FrontDependeDaApi, (_, _) => true, Nome).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("9: Fatia sem flag no Fluxo revertido não trava")]
        public void FatiaSemFlagNaoTrava()
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/p", "p", Stack.Dotnet);
            projeto.Id = 10;
            var f = EntregaEntity.Abrir(App, Quem, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value.Fluxos[0];
            f.Id = 1;

            RegrasDoRollback.ConferirDependenteLigado(f, new HashSet<long> { 10 }, FrontDependeDaApi, (_, _) => true, Nome).IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("6: a Liberação liberada, liberando ou com falha volta a aguardando; aguardando continua")]
        [InlineData(EstadoLiberacao.Liberada)]
        [InlineData(EstadoLiberacao.Liberando)]
        [InlineData(EstadoLiberacao.FalhaAoLiberar)]
        [InlineData(EstadoLiberacao.Aguardando)]
        public void LiberacaoVoltaAAguardando(EstadoLiberacao inicial)
        {
            var l = LiberacaoDaFatiaEntity.Criar(1, 2, "B2", false, T0);
            if (inicial != EstadoLiberacao.Aguardando)
                l.Decidir("sub", "Fulano", T0);
            if (inicial == EstadoLiberacao.Liberada)
                l.MarcarLiberada(T0);
            if (inicial == EstadoLiberacao.FalhaAoLiberar)
                l.MarcarFalhaAoLiberar();

            l.VoltarPorRollback().IsSuccess.Should().BeTrue();

            l.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("6: o flag do Projeto desliga e fica aplicando, mesmo com a aplicação anterior em curso")]
        public void FlagDesligaMesmoAplicando()
        {
            var flag = FlagDoAmbienteEntity.Criar(10, "B2", true, "sub", T0);

            flag.DesligarPorRollback("sub-pub", T0.AddMinutes(1));

            (flag.Ligado, flag.Estado, flag.AtualizadoPorSub).Should().Be((false, EstadoDoFlag.Aplicando, "sub-pub"));
        }
    }
}
