using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E7.2 (critério 8): o flag de uma Fatia em um Projeto só liga se, em cada Projeto de que ele depende, a mesma Fatia já está liberada
    // (flag ligado e aplicado) ou vai na mesma decisão.
    [Trait("Fatia", "E7")]
    public class TravaDeDependenciaDeFlagE7Tests
    {
        private const long Api = 10, Front = 11;
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static readonly (long, long)[] FrontDependeDaApi = [(Front, Api)];

        private static string Nome(long id) => id == Api ? "api" : "front";

        private static FlagDoAmbienteEntity Flag(long projeto, string fatia, bool ligado, bool aplicado)
        {
            var f = FlagDoAmbienteEntity.Criar(projeto, fatia, ligado, "sub", T0);
            if (aplicado)
                f.MarcarAplicado(T0);
            return f;
        }

        [Fact, DisplayName("8: a Fatia vai nos dois Projetos na mesma decisão: a ordem das Ações resolve, sem recusa")]
        public void MesmaDecisao()
        {
            var r = TravaDeDependenciaDeFlag.Validar(
                [new AlvoDeFlag("B2", Api), new AlvoDeFlag("B2", Front)], FrontDependeDaApi, [], Nome);

            r.IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("8: o Projeto de que depende já tem a Fatia liberada (ligada e aplicada): sem recusa")]
        public void JaLiberada()
        {
            var r = TravaDeDependenciaDeFlag.Validar([new AlvoDeFlag("B2", Front)], FrontDependeDaApi, [Flag(Api, "B2", true, true)], Nome);

            r.IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("8: a Fatia existe no Projeto de que depende mas não está liberada: 409 flag.dependencia-nao-liberada com Fatia e Projeto")]
        [InlineData(false, true)]   // desligada
        [InlineData(true, false)]   // ligada mas ainda aplicando
        public void NaoLiberada(bool ligado, bool aplicado)
        {
            var r = TravaDeDependenciaDeFlag.Validar([new AlvoDeFlag("B2", Front)], FrontDependeDaApi, [Flag(Api, "B2", ligado, aplicado)], Nome);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("flag.dependencia-nao-liberada");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            r.Errors[0].Message.Should().Contain("B2").And.Contain("api");
        }

        [Fact, DisplayName("8: Fatia sem linha no Projeto de que depende (sem Fluxo ali): sem recusa")]
        public void SemFluxoAli()
        {
            var r = TravaDeDependenciaDeFlag.Validar([new AlvoDeFlag("B2", Front)], FrontDependeDaApi, [Flag(Api, "B9", false, true)], Nome);

            r.IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("8: Projeto sem dependência não é travado")]
        public void SemDependencia()
        {
            var r = TravaDeDependenciaDeFlag.Validar([new AlvoDeFlag("B2", Api)], [], [Flag(Front, "B2", false, true)], Nome);

            r.IsSuccess.Should().BeTrue();
        }
    }
}
