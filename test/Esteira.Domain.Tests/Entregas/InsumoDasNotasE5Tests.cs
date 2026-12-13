using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E5.1: insumos do CI por Fluxo (endpoints, rotas, screenshots); texto de terceiro, validado antes de gravar.
    [Trait("Fatia", "E5")]
    public class InsumoDasNotasE5Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        private static EndpointMudado Ep(string mudanca = "adicionado") => new("GET", "/api/v1/x", mudanca, "resumo");
        private static RotaMudada Rota(string mudanca = "alterado") => new("/entregas/:id", mudanca);
        private static ScreenshotDaRota Shot(string url = "https://ci.exemplo.com/s.png") => new("/entregas/:id", url);

        private static Result<InsumoDasNotasEntity> Criar(
            IReadOnlyList<EndpointMudado>? eps = null, IReadOnlyList<RotaMudada>? rotas = null, IReadOnlyList<ScreenshotDaRota>? shots = null)
            => InsumoDasNotasEntity.Criar(7, eps ?? [], rotas ?? [], shots ?? [], T0);

        [Fact, DisplayName("Criar válido: guarda as três listas e RecebidoEm")]
        public void CriarValido()
        {
            var r = Criar([Ep(), Ep("removido")], [Rota()], [Shot()]);

            r.IsSuccess.Should().BeTrue();
            r.Value.FluxoId.Should().Be(7);
            r.Value.Endpoints.Should().HaveCount(2);
            r.Value.Rotas.Should().HaveCount(1);
            r.Value.Screenshots.Should().HaveCount(1);
            r.Value.RecebidoEm.Should().Be(T0);
        }

        [Fact, DisplayName("Listas vazias são válidas; resumo é opcional")]
        public void Vazio()
        {
            Criar().IsSuccess.Should().BeTrue();
            Criar([new EndpointMudado("GET", "/x", "alterado", null)]).IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("mudanca só adicionado|alterado|removido")]
        [InlineData("adicionado", true)]
        [InlineData("alterado", true)]
        [InlineData("removido", true)]
        [InlineData("Adicionado", false)]
        [InlineData("", false)]
        [InlineData("novo", false)]
        public void Mudanca(string mudanca, bool valido)
        {
            Criar([Ep(mudanca)]).IsSuccess.Should().Be(valido);
            Criar(rotas: [Rota(mudanca)]).IsSuccess.Should().Be(valido);
        }

        [Fact, DisplayName("Limites: 200 endpoints, 200 rotas, 20 screenshots passam; um a mais é recusado")]
        public void Limites()
        {
            Criar(Enumerable.Repeat(Ep(), 200).ToList()).IsSuccess.Should().BeTrue();
            Criar(Enumerable.Repeat(Ep(), 201).ToList()).IsSuccess.Should().BeFalse();
            Criar(rotas: Enumerable.Repeat(Rota(), 200).ToList()).IsSuccess.Should().BeTrue();
            Criar(rotas: Enumerable.Repeat(Rota(), 201).ToList()).IsSuccess.Should().BeFalse();
            Criar(shots: Enumerable.Repeat(Shot(), 20).ToList()).IsSuccess.Should().BeTrue();
            Criar(shots: Enumerable.Repeat(Shot(), 21).ToList()).IsSuccess.Should().BeFalse();
        }

        [Theory, DisplayName("url só https absoluta de até 500 caracteres")]
        [InlineData("https://ci.exemplo.com/a.png", true)]
        [InlineData("http://ci.exemplo.com/a.png", false)]
        [InlineData("javascript:alert(1)", false)]
        [InlineData("//ci.exemplo.com/a.png", false)]
        [InlineData("/a.png", false)]
        [InlineData("", false)]
        public void Url(string url, bool valido)
            => Criar(shots: [Shot(url)]).IsSuccess.Should().Be(valido);

        [Fact, DisplayName("url com 500 caracteres passa; 501 é recusada")]
        public void UrlTamanho()
        {
            var base500 = "https://ci.exemplo.com/" + new string('a', 500 - "https://ci.exemplo.com/".Length);
            base500.Length.Should().Be(500);

            Criar(shots: [Shot(base500)]).IsSuccess.Should().BeTrue();
            Criar(shots: [Shot(base500 + "a")]).IsSuccess.Should().BeFalse();
        }

        [Theory, DisplayName("método, caminho e rota vazios são recusados")]
        [InlineData("", "/x")]
        [InlineData("GET", " ")]
        public void CamposObrigatorios(string metodo, string caminho)
        {
            Criar([new EndpointMudado(metodo, caminho, "alterado", null)]).IsSuccess.Should().BeFalse();
            Criar(rotas: [new RotaMudada(caminho, "alterado")]).IsSuccess.Should().Be(!string.IsNullOrWhiteSpace(caminho));
        }

        [Fact, DisplayName("Falha é Validation com code pipeline.corpo-invalido")]
        public void CodigoDoErro()
        {
            var r = Criar([Ep("novo")]);

            r.Errors[0].Code.Should().Be("pipeline.corpo-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Validation);
        }

        [Fact, DisplayName("Substituir troca as listas e RecebidoEm; inválido não muda nada")]
        public void Substituir()
        {
            var i = Criar([Ep()]).Value;
            var depois = T0.AddMinutes(3);

            i.Substituir([], [Rota()], [], depois).IsSuccess.Should().BeTrue();
            i.Endpoints.Should().BeEmpty();
            i.Rotas.Should().HaveCount(1);
            i.RecebidoEm.Should().Be(depois);

            i.Substituir([Ep("x")], [], [], depois.AddMinutes(1)).IsSuccess.Should().BeFalse();
            i.Rotas.Should().HaveCount(1);
            i.RecebidoEm.Should().Be(depois);
        }
    }
}
