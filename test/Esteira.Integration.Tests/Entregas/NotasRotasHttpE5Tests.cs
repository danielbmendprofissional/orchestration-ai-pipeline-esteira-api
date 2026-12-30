using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E5.2 (critérios 1 a 4 e 15) na borda HTTP: GET notas e POST notas/gerar com PostgreSQL real, sessão simulada e GitLab falso.
    [Trait("Fatia", "E5")]
    public sealed class NotasRotasHttpE5Tests : IClassFixture<ApiDeTeste>
    {
        private const long Workspace = 4242;
        private const string Mapa = "## Mapa de fatias\n\n| Status | # | Fatia | Repositório |\n|---|---|---|---|\n"
            + "| — | B2 | Result pattern — [spec](feature/base/02-result.md) · #2 | api |\n"
            + "| — | B3 | Sessão BFF — [spec](feature/base/04-sessao.md) · #12 | api |\n";
        private const string SpecB2 = "# B2 — Result\n\n## Ideia\nErros viram Result.\n\n## Dados\nx\n";

        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public NotasRotasHttpE5Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string e5) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E5", e5);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IGitLab>();
                s.AddSingleton(_gitlab);
            });
        });

        private static string Base(ExcecoesHttp.Cenario c) => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/notas";

        private void GitLabLeUmaVez(string mapa = Mapa)
        {
            _gitlab.ObterArquivoAsync(Arg.Any<string>(), Workspace, "specs/README.md", "main", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(mapa));
            _gitlab.ObterArquivoAsync(Arg.Any<string>(), Workspace, "specs/feature/base/02-result.md", "main", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(SpecB2));
            _gitlab.ObterArquivoAsync(Arg.Any<string>(), Workspace, "specs/feature/base/04-sessao.md", "main", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(null));
        }

        private async Task<ExcecoesHttp.Cenario> CenaAsync(bool hmlComecou, bool comWorkspace = true)
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            if (comWorkspace)
                (await ctx.Set<AplicacaoEntity>().SingleAsync(a => a.Id == c.Id, Ct)).DefinirWorkspace(Workspace, "g/ws").IsSuccess.Should().BeTrue();
            if (hmlComecou)
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(8101, Agora).IsSuccess.Should().BeTrue();
            }
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task<List<NotaDeEntregaEntity>> NotasNoBancoAsync(ExcecoesHttp.Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<NotaDeEntregaEntity>().AsNoTracking().Where(n => n.FluxoId == c.Pipeline.Fluxo.Id).OrderBy(n => n.Id).ToListAsync(Ct);
        }

        [Fact, DisplayName("15: GET antes de o Fluxo começar: indisponivel, sem Notas e sem botões")]
        public async Task Indisponivel()
        {
            var c = await CenaAsync(hmlComecou: false);

            var r = await EnviarAsync(_ligada, HttpMethod.Get, Base(c), await SessaoAsync(_ligada, c.Membro));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = await JsonAsync(r);
            json["estado"]!.GetValue<string>().Should().Be("indisponivel");
            json["notas"]!.AsArray().Should().BeEmpty();
            json["mudancasTecnicas"].Should().BeNull();
            json["permissoes"]!["podeEditar"]!.GetValue<bool>().Should().BeFalse();
            json["permissoes"]!["podeGerar"]!.GetValue<bool>().Should().BeFalse();
        }

        [Fact, DisplayName("2: GET com o hml em andamento e sem Notas: pendente; Membro pode gerar, Publicador só lê")]
        public async Task Pendente()
        {
            var c = await CenaAsync(hmlComecou: true);

            var membro = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Base(c), await SessaoAsync(_ligada, c.Membro)));
            var publicador = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Base(c), await SessaoAsync(_ligada, c.Publicador)));

            membro["estado"]!.GetValue<string>().Should().Be("pendente");
            membro["permissoes"]!["podeGerar"]!.GetValue<bool>().Should().BeTrue();
            publicador["estado"]!.GetValue<string>().Should().Be("pendente");
            publicador["permissoes"]!["podeEditar"]!.GetValue<bool>().Should().BeFalse();
            publicador["permissoes"]!["podeGerar"]!.GetValue<bool>().Should().BeFalse();
        }

        [Fact, DisplayName("1: Gerar cria uma Nota por Fatia (título do mapa, texto = Ideia ou título); GET passa a pronta")]
        public async Task GerarEDepoisPronta()
        {
            var c = await CenaAsync(hmlComecou: true);
            GitLabLeUmaVez();

            var gerar = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/gerar", await SessaoAsync(_ligada, c.Membro));
            var leitura = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Base(c), await SessaoAsync(_ligada, c.Aprovador)));

            gerar.StatusCode.Should().Be(HttpStatusCode.NoContent);
            leitura["estado"]!.GetValue<string>().Should().Be("pronta");
            var notas = leitura["notas"]!.AsArray();
            notas.Select(n => n!["codigoFatia"]!.GetValue<string>()).Should().Equal("B2", "B3");
            notas[0]!["titulo"]!.GetValue<string>().Should().Be("Result pattern");
            notas[0]!["texto"]!.GetValue<string>().Should().Be("Erros viram Result.");
            notas[0]!["origem"]!.GetValue<string>().Should().Be("gerada");
            notas[0]!["versao"]!.GetValue<int>().Should().Be(1);
            notas[1]!["texto"]!.GetValue<string>().Should().Be("Sessão BFF");
            leitura["permissoes"]!["podeGerar"]!.GetValue<bool>().Should().BeFalse();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<FluxoEntity>().AsNoTracking().SingleAsync(f => f.Id == c.Pipeline.Fluxo.Id, Ct)).NotasGeradasEm.Should().NotBeNull();
        }

        [Fact, DisplayName("3: Gerar de novo não sobrescreve a Nota editada")]
        public async Task GerarNaoSobrescreve()
        {
            var c = await CenaAsync(hmlComecou: true);
            GitLabLeUmaVez();
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var editada = NotaDeEntregaEntity.Criar(c.Pipeline.Fluxo.Id, "B2", "Result pattern", "original", Agora).Value;
                editada.Editar("texto do humano", "sub-x", "Beto", Agora).IsSuccess.Should().BeTrue();
                ctx.Add(editada);
                await ctx.SaveChangesAsync(Ct);
            }

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/gerar", await SessaoAsync(_ligada, c.Aprovador));

            r.StatusCode.Should().Be(HttpStatusCode.NoContent);
            var notas = await NotasNoBancoAsync(c);
            notas.Select(n => n.CodigoFatia).Should().Equal("B2", "B3");
            notas[0].Texto.Should().Be("texto do humano");
            notas[0].Origem.Should().Be(OrigemDaNota.Editada);
        }

        [Fact, DisplayName("2: GitLab fora ao Gerar: 503 notas.leitura-indisponivel, nada gravado e a leitura segue pendente")]
        public async Task GitLabFora()
        {
            var c = await CenaAsync(hmlComecou: true);
            _gitlab.ObterArquivoAsync(Arg.Any<string>(), Workspace, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<string?>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/gerar", await SessaoAsync(_ligada, c.Membro));
            var leitura = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Base(c), await SessaoAsync(_ligada, c.Membro)));

            r.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await CodigoAsync(r)).Should().Be("notas.leitura-indisponivel");
            (await NotasNoBancoAsync(c)).Should().BeEmpty();
            leitura["estado"]!.GetValue<string>().Should().Be("pendente");
        }

        [Fact, DisplayName("4: Gerar antes de o Fluxo começar recusa 409 notas.fluxo-nao-comecou e não lê o GitLab")]
        public async Task GerarSemHml()
        {
            var c = await CenaAsync(hmlComecou: false);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/gerar", await SessaoAsync(_ligada, c.Membro));

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(r)).Should().Be("notas.fluxo-nao-comecou");
            await _gitlab.DidNotReceiveWithAnyArgs().ObterArquivoAsync(default!, default, default!, default!, default);
        }

        [Fact, DisplayName("Gerar: Publicador recebe 403 acesso.papel-insuficiente; pessoa sem papel, 404")]
        public async Task GerarPermissoes()
        {
            var c = await CenaAsync(hmlComecou: true);
            GitLabLeUmaVez();

            var publicador = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/gerar", await SessaoAsync(_ligada, c.Publicador));
            var semPapel = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/gerar", await SessaoAsync(_ligada, c.Outro));
            var leituraSemPapel = await EnviarAsync(_ligada, HttpMethod.Get, Base(c), await SessaoAsync(_ligada, c.Outro));

            publicador.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodigoAsync(publicador)).Should().Be("acesso.papel-insuficiente");
            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            leituraSemPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await NotasNoBancoAsync(c)).Should().BeEmpty();
        }

        [Theory, DisplayName("14: Features:E5 desligada: as duas rotas respondem 404 e nada é gravado")]
        [InlineData("GET", "")]
        [InlineData("POST", "/gerar")]
        public async Task FlagDesligada(string metodo, string sufixo)
        {
            var c = await CenaAsync(hmlComecou: true);
            GitLabLeUmaVez();

            var r = await EnviarAsync(_desligada, new HttpMethod(metodo), Base(c) + sufixo, await SessaoAsync(_desligada, c.Aprovador));

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await NotasNoBancoAsync(c)).Should().BeEmpty();
        }

        [Fact, DisplayName("3: dois Gerar simultâneos (barreira no GitLab): nenhum 500, uma Nota por Fatia e o Fluxo marcado")]
        public async Task GerarContraGerar()
        {
            var c = await CenaAsync(hmlComecou: true);
            GitLabLeUmaVez();
            var chegaram = 0;
            var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _gitlab.ObterArquivoAsync(Arg.Any<string>(), Workspace, "specs/README.md", "main", Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    if (Interlocked.Increment(ref chegaram) >= 2)
                        liberar.TrySetResult();
                    await liberar.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    return Result<string?>.Sucesso(Mapa);
                });
            var sessaoA = await SessaoAsync(_ligada, c.Membro);
            var sessaoB = await SessaoAsync(_ligada, c.Aprovador);

            var respostas = await Task.WhenAll(
                EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/gerar", sessaoA),
                EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/gerar", sessaoB));

            // Quem perde o índice único vira no-op (204); quem perde o token do Fluxo recebe o 409 de domínio. Nunca 500.
            respostas.Select(r => r.StatusCode).Should().OnlyContain(s => s == HttpStatusCode.NoContent || s == HttpStatusCode.Conflict);
            respostas.Should().Contain(r => r.StatusCode == HttpStatusCode.NoContent);
            (await NotasNoBancoAsync(c)).Select(n => n.CodigoFatia).Should().BeEquivalentTo(["B2", "B3"]);
        }
    }
}
