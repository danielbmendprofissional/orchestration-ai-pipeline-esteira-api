using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E3c.4 (spec 16, critério 13): quem pediu não aprova; o MOR que pediu aprova como autoaprovação, com motivo.
    [Trait("Fatia", "E3c")]
    public class HotfixDecisaoE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static PessoaEntity Pessoa(long id) => Id(PessoaEntity.Criar($"sub-{id}", "Fulano", "f@x.com", T0), id);

        private static PedidoDeHotfixEntity PedidoDe(PessoaEntity quemPediu)
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "g/api", "api", Stack.Dotnet), 10);
            return PedidoDeHotfixEntity.Criar(aplicacao, projeto, 42, "Login", ExecutorDoHotfix.Humano, quemPediu, T0).Value;
        }

        [Theory, DisplayName("13: quem não pediu aprova, sem motivo ou com motivo válido, sem autoaprovação")]
        [InlineData(null)]
        [InlineData("revisei a correção")]
        public void OutraPessoa(string? motivo)
        {
            var r = PedidoDe(Pessoa(1)).ValidarAprovacao(Pessoa(2), false, motivo);

            (r.IsSuccess, r.IsSuccess && r.Value).Should().Be((true, false));
        }

        [Theory, DisplayName("13: quem pediu e não é MOR recebe 403, com ou sem motivo")]
        [InlineData(null)]
        [InlineData("revisei a correção")]
        public void QuemPediu(string? motivo)
        {
            var quem = Pessoa(1);

            var r = PedidoDe(quem).ValidarAprovacao(quem, false, motivo);

            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("hotfix.quem-pediu-nao-aprova", TipoErro.Forbidden));
        }

        [Fact, DisplayName("13: o MOR que pediu aprova com motivo, como autoaprovação")]
        public void MorQuePediu()
        {
            var quem = Pessoa(1);

            var r = PedidoDe(quem).ValidarAprovacao(quem, true, "incidente em produção");

            (r.IsSuccess, r.IsSuccess && r.Value).Should().Be((true, true));
        }

        [Theory, DisplayName("13: motivo ausente na autoaprovação, curto ou longo demais é recusado")]
        [InlineData(true, null)]
        [InlineData(true, "curto")]
        [InlineData(true, "          ")]
        [InlineData(false, "curto")]
        public void MotivoInvalido(bool proprio, string? motivo)
        {
            var quem = Pessoa(1);

            var r = PedidoDe(quem).ValidarAprovacao(proprio ? quem : Pessoa(2), proprio, motivo);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("hotfix.motivo-da-aprovacao-invalido");
            PedidoDe(quem).ValidarAprovacao(quem, true, new string('a', 2001)).IsSuccess.Should().BeFalse();
        }
    }
}
