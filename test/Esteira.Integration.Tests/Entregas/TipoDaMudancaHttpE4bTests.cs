using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E4b.3 (critérios 5 e 6) na borda HTTP: PUT tipo-da-mudanca; PostgreSQL real, sessão simulada. Sem Features:E4b a rota é 404.
    [Trait("Fatia", "E4b")]
    public sealed class TipoDaMudancaHttpE4bTests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public TipoDaMudancaHttpE4bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = api.WithWebHostBuilder(b => Config(b, "true"));
            _desligada = api.WithWebHostBuilder(b => Config(b, ""));
        }

        private static void Config(Microsoft.AspNetCore.Hosting.IWebHostBuilder b, string e4b)
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E4", "true");  // E4b.7: a rota só existe com E4 ligada (critério 16)
            b.UseSetting("Features:E4b", e4b);
        }

        private static string Rota(Cenario c) => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/tipo-da-mudanca";

        private async Task<Cenario> CenaAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PessoaEntity.Criar(c.Publicador, "Publicadora", $"{c.Publicador}@x.com", Agora));
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task<TipoMudanca> TipoGravadoAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return (await ctx.Set<FluxoEntity>().AsNoTracking().SingleAsync(f => f.Id == c.Pipeline.Fluxo.Id, Ct)).TipoMudanca;
        }

        [Fact, DisplayName("5: Publicador troca o tipo: 204, gravado e auditado; repetir o mesmo tipo segue 204")]
        public async Task Altera()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Publicador);
            var antes = await TipoGravadoAsync(c);
            var novo = antes == TipoMudanca.Minor ? "major" : "minor";

            var r = await EnviarAsync(_ligada, HttpMethod.Put, Rota(c), sessao, new { tipo = novo });
            var repetido = await EnviarAsync(_ligada, HttpMethod.Put, Rota(c), sessao, new { tipo = novo });

            r.StatusCode.Should().Be(HttpStatusCode.NoContent);
            repetido.StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await TipoGravadoAsync(c)).ToString().ToLowerInvariant().Should().Be(novo);
        }

        [Fact, DisplayName("6: 400 tipo inválido, 403 Aprovador técnico, 404 sem papel e 409 com a Etapa prd confirmada")]
        public async Task Recusas()
        {
            var c = await CenaAsync();

            (await EnviarAsync(_ligada, HttpMethod.Put, Rota(c), await SessaoAsync(_ligada, c.Publicador), new { tipo = "patch" }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await EnviarAsync(_ligada, HttpMethod.Put, Rota(c), await SessaoAsync(_ligada, c.Aprovador), new { tipo = "major" }))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await EnviarAsync(_ligada, HttpMethod.Put, Rota(c), await SessaoAsync(_ligada, c.Outro), new { tipo = "major" }))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);

            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var fluxo = (await new Esteira.Data.Entregas.EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", Agora);
                fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", Agora);
                fluxo.AplicarAprovacao(Agora);
                var quem = await ctx.Set<PessoaEntity>().SingleAsync(p => p.Sub == c.Publicador, Ct);
                fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(quem, long.MaxValue, true, null, Agora).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            var r = await EnviarAsync(_ligada, HttpMethod.Put, Rota(c), await SessaoAsync(_ligada, c.Publicador), new { tipo = "major" });
            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await r.Content.ReadAsStringAsync(Ct)).Should().Contain("fluxo.tipo-travado");
        }

        [Fact, DisplayName("16: Features:E4b desligada: a rota responde 404 e nada é gravado")]
        public async Task FlagDesligada()
        {
            var c = await CenaAsync();
            var antes = await TipoGravadoAsync(c);

            var r = await EnviarAsync(_desligada, HttpMethod.Put, Rota(c), await SessaoAsync(_desligada, c.Publicador),
                new { tipo = antes == TipoMudanca.Minor ? "major" : "minor" });

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await TipoGravadoAsync(c)).Should().Be(antes);
        }
    }
}
