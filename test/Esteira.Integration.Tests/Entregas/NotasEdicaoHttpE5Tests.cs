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
    // E5.3 (critérios 8 a 13) na borda HTTP: PUT notas/{fatia} e POST notas/{fatia}/regenerar com PostgreSQL real, sessão simulada e GitLab falso.
    // As corridas usam uma barreira logo depois de as duas chamadas lerem a Nota (mesma Versao): uma grava, a outra recebe 409, nunca 500.
    [Trait("Fatia", "E5")]
    public sealed class NotasEdicaoHttpE5Tests : IClassFixture<ApiDeTeste>
    {
        private const long Workspace = 4242;
        private const string Mapa = "## Mapa de fatias\n\n| Status | # | Fatia | Repositório |\n|---|---|---|---|\n"
            + "| — | B2 | Result pattern — [spec](feature/base/02-result.md) · #2 | api |\n";
        private const string SpecB2 = "# B2 — Result\n\n## Ideia\nErros viram Result.\n\n## Dados\nx\n";
        private const string TextoSecreto = "Texto secreto do editor";

        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly BarreiraDeLeitura _barreira = new();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public NotasEdicaoHttpE5Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        // Decorador do repositório: depois de ler a Nota, espera a outra chamada ler também (só quando a barreira está armada).
        private sealed class BarreiraDeLeitura
        {
            public bool Armada;
            public int Chegaram;
            public readonly TaskCompletionSource Liberar = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class NotasComBarreira(INotasRepositorio interno, BarreiraDeLeitura barreira) : INotasRepositorio
        {
            public Task<IReadOnlyList<NotaDeEntregaEntity>> ListarDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default)
                => interno.ListarDoFluxoAsync(fluxoId, cancellationToken);

            public Task AdicionarAsync(NotaDeEntregaEntity nota, CancellationToken cancellationToken = default) => interno.AdicionarAsync(nota, cancellationToken);

            public async Task<NotaDeEntregaEntity?> ObterPorCodigoAsync(long fluxoId, string codigoFatia, CancellationToken cancellationToken = default)
            {
                var nota = await interno.ObterPorCodigoAsync(fluxoId, codigoFatia, cancellationToken);
                if (barreira.Armada)
                {
                    if (Interlocked.Increment(ref barreira.Chegaram) >= 2)
                        barreira.Liberar.TrySetResult();
                    await barreira.Liberar.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
                }
                return nota;
            }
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
                s.RemoveAll<INotasRepositorio>();
                s.AddScoped<INotasRepositorio>(sp => new NotasComBarreira(ActivatorUtilities.CreateInstance<NotasRepositorio>(sp), _barreira));
            });
        });

        private static string Base(ExcecoesHttp.Cenario c) => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/notas";

        private static string Fatia(ExcecoesHttp.Cenario c, string codigo = "B2") => $"{Base(c)}/{codigo}";

        private void GitLabLe()
        {
            _gitlab.ObterArquivoAsync(Arg.Any<string>(), Workspace, "specs/README.md", "main", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(Mapa));
            _gitlab.ObterArquivoAsync(Arg.Any<string>(), Workspace, "specs/feature/base/02-result.md", "main", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(SpecB2));
        }

        private async Task<ExcecoesHttp.Cenario> CenaAsync(bool comNota = true, bool superado = false)
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<AplicacaoEntity>().SingleAsync(a => a.Id == c.Id, Ct)).DefinirWorkspace(Workspace, "g/ws").IsSuccess.Should().BeTrue();
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(8101, Agora).IsSuccess.Should().BeTrue();
            if (comNota)
            {
                ctx.Add(NotaDeEntregaEntity.Criar(c.Pipeline.Fluxo.Id, "B2", "Result pattern", "Erros viram Result.", Agora).Value);
                fluxo.MarcarNotasGeradas(Agora);
            }
            if (superado)
                fluxo.Superar(99, Agora).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task<NotaDeEntregaEntity> NotaAsync(ExcecoesHttp.Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<NotaDeEntregaEntity>().AsNoTracking().SingleAsync(n => n.FluxoId == c.Pipeline.Fluxo.Id, Ct);
        }

        private static object Corpo(string? texto, int? versao = 1) => new { texto, versao };

        [Fact, DisplayName("8: Membro salva com a versão atual: 204, origem editada, quem, versão 2; o GET devolve a edição")]
        public async Task Edita()
        {
            var c = await CenaAsync();

            var r = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), await SessaoAsync(_ligada, c.Membro), Corpo(TextoSecreto));
            var leitura = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Base(c), await SessaoAsync(_ligada, c.Aprovador)));

            r.StatusCode.Should().Be(HttpStatusCode.NoContent);
            var nota = await NotaAsync(c);
            nota.Texto.Should().Be(TextoSecreto);
            nota.Origem.Should().Be(OrigemDaNota.Editada);
            nota.Versao.Should().Be(2);
            nota.EditadaPorSub.Should().Be(c.Membro);
            nota.EditadaEm.Should().NotBeNull();
            var n = leitura["notas"]![0]!;
            n["origem"]!.GetValue<string>().Should().Be("editada");
            n["versao"]!.GetValue<int>().Should().Be(2);
            n["texto"]!.GetValue<string>().Should().Be(TextoSecreto);
        }

        [Fact, DisplayName("8: editar e regenerar gravam RegistroAuditoria (quem, Fatia) sem nenhum texto")]
        public async Task Auditoria()
        {
            var c = await CenaAsync();
            GitLabLe();
            var sessao = await SessaoAsync(_ligada, c.Membro);

            (await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), sessao, Corpo(TextoSecreto))).StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await EnviarAsync(_ligada, HttpMethod.Post, Fatia(c) + "/regenerar", sessao)).StatusCode.Should().Be(HttpStatusCode.NoContent);

            var nota = await NotaAsync(c);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var registros = await ctx.Set<RegistroAuditoriaEntity>().AsNoTracking().Where(r => r.EntidadePublicId == nota.PublicId).OrderBy(r => r.Id).ToListAsync(Ct);
            registros.Should().HaveCount(2);
            registros.Should().OnlyContain(r => r.Entidade == "NotaDeEntrega" && r.Usuario == c.Membro && r.ObjetoCodigo == "B2");
            registros.Should().OnlyContain(r => r.Antes!.Contains(c.Pipeline.Fluxo.PublicId.ToString()) && r.Depois!.Contains(c.Pipeline.Fluxo.PublicId.ToString()));
            registros.Should().OnlyContain(r => !(r.Antes + r.Depois).Contains(TextoSecreto) && !(r.Antes + r.Depois).Contains("Erros viram Result."));
        }

        [Fact, DisplayName("12: Aprovador técnico edita; Publicador recebe 403 acesso.papel-insuficiente; pessoa sem papel, 404")]
        public async Task Papeis()
        {
            var c = await CenaAsync();

            var aprovador = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), await SessaoAsync(_ligada, c.Aprovador), Corpo("a"));
            var publicador = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), await SessaoAsync(_ligada, c.Publicador), Corpo("b", 2));
            var publicadorRegen = await EnviarAsync(_ligada, HttpMethod.Post, Fatia(c) + "/regenerar", await SessaoAsync(_ligada, c.Publicador));
            var semPapel = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), await SessaoAsync(_ligada, c.Outro), Corpo("c", 2));

            aprovador.StatusCode.Should().Be(HttpStatusCode.NoContent);
            foreach (var r in new[] { publicador, publicadorRegen })
            {
                r.StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await CodigoAsync(r)).Should().Be("acesso.papel-insuficiente");
            }
            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await NotaAsync(c)).Texto.Should().Be("a");
        }

        [Theory, DisplayName("9: texto vazio ou com 4001 caracteres: 422 notas.texto-invalido e nada gravado")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        [InlineData("LONGO")]
        public async Task TextoInvalido(string? texto)
        {
            var c = await CenaAsync();
            texto = texto == "LONGO" ? new string('a', 4001) : texto;

            var r = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), await SessaoAsync(_ligada, c.Membro), Corpo(texto));

            r.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await CodigoAsync(r)).Should().Be("notas.texto-invalido");
            var nota = await NotaAsync(c);
            nota.Versao.Should().Be(1);
            nota.Texto.Should().Be("Erros viram Result.");
        }

        [Fact, DisplayName("9: exatamente 4000 caracteres é aceito")]
        public async Task Limite4000()
        {
            var c = await CenaAsync();

            var r = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), await SessaoAsync(_ligada, c.Membro), Corpo(new string('a', 4000)));

            r.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        [Theory, DisplayName("8/10: versão que não é a atual (ou ausente): 409 notas.conflito-de-edicao e nada gravado")]
        [InlineData(7)]
        [InlineData(0)]
        public async Task VersaoErrada(int versao)
        {
            var c = await CenaAsync();

            var r = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), await SessaoAsync(_ligada, c.Membro), Corpo("novo", versao));

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(r)).Should().Be("notas.conflito-de-edicao");
            (await NotaAsync(c)).Texto.Should().Be("Erros viram Result.");
        }

        [Fact, DisplayName("Fatia sem Nota: 404 notas.nao-encontrada em editar e regenerar")]
        public async Task Inexistente()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Membro);

            var editar = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c, "B9"), sessao, Corpo("x"));
            var regenerar = await EnviarAsync(_ligada, HttpMethod.Post, Fatia(c, "B9") + "/regenerar", sessao);

            foreach (var r in new[] { editar, regenerar })
            {
                r.StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await CodigoAsync(r)).Should().Be("notas.nao-encontrada");
            }
        }

        [Fact, DisplayName("13: Fluxo Superado recusa editar e regenerar com 409 notas.fluxo-superado e a leitura segue")]
        public async Task Superado()
        {
            var c = await CenaAsync(superado: true);
            GitLabLe();
            var sessao = await SessaoAsync(_ligada, c.Membro);

            var editar = await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), sessao, Corpo("x"));
            var regenerar = await EnviarAsync(_ligada, HttpMethod.Post, Fatia(c) + "/regenerar", sessao);
            var leitura = await EnviarAsync(_ligada, HttpMethod.Get, Base(c), sessao);

            foreach (var r in new[] { editar, regenerar })
            {
                r.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await CodigoAsync(r)).Should().Be("notas.fluxo-superado");
            }
            leitura.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonAsync(leitura))["permissoes"]!["podeEditar"]!.GetValue<bool>().Should().BeFalse();
        }

        [Theory, DisplayName("Features:E5 desligada: PUT e POST regenerar respondem 404 e nada é gravado")]
        [InlineData("PUT", "")]
        [InlineData("POST", "/regenerar")]
        public async Task FlagDesligada(string metodo, string sufixo)
        {
            var c = await CenaAsync();
            GitLabLe();

            var r = await EnviarAsync(_desligada, new HttpMethod(metodo), Fatia(c) + sufixo, await SessaoAsync(_desligada, c.Membro), metodo == "PUT" ? Corpo("x") : null);

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await NotaAsync(c)).Versao.Should().Be(1);
        }

        [Fact, DisplayName("11: Regenerar descarta a edição: texto montado do mapa e da spec, origem gerada, versão + 1")]
        public async Task Regenera()
        {
            var c = await CenaAsync();
            GitLabLe();
            var sessao = await SessaoAsync(_ligada, c.Membro);
            (await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), sessao, Corpo(TextoSecreto))).StatusCode.Should().Be(HttpStatusCode.NoContent);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Fatia(c) + "/regenerar", sessao);

            r.StatusCode.Should().Be(HttpStatusCode.NoContent);
            var nota = await NotaAsync(c);
            nota.Texto.Should().Be("Erros viram Result.");
            nota.Titulo.Should().Be("Result pattern");
            nota.Origem.Should().Be(OrigemDaNota.Gerada);
            nota.Versao.Should().Be(3);
            nota.EditadaPorSub.Should().BeNull();
        }

        [Fact, DisplayName("11: GitLab fora ao regenerar: 503 notas.leitura-indisponivel e a Nota editada fica como estava")]
        public async Task RegenerarGitLabFora()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Membro);
            (await EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), sessao, Corpo(TextoSecreto))).StatusCode.Should().Be(HttpStatusCode.NoContent);
            _gitlab.ObterArquivoAsync(Arg.Any<string>(), Workspace, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<string?>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Fatia(c) + "/regenerar", sessao);

            r.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await CodigoAsync(r)).Should().Be("notas.leitura-indisponivel");
            var nota = await NotaAsync(c);
            nota.Texto.Should().Be(TextoSecreto);
            nota.Versao.Should().Be(2);
        }

        [Fact, DisplayName("10: duas edições com a mesma versão (barreira após a leitura): uma 204, outra 409, nunca 500; Versao 2")]
        public async Task EdicaoContraEdicao()
        {
            var c = await CenaAsync();
            _barreira.Armada = true;
            var sessaoA = await SessaoAsync(_ligada, c.Membro);
            var sessaoB = await SessaoAsync(_ligada, c.Aprovador);

            var respostas = await Task.WhenAll(
                EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), sessaoA, Corpo("texto A")),
                EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), sessaoB, Corpo("texto B")));

            respostas.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.NoContent, HttpStatusCode.Conflict]);
            var perdedora = respostas.Single(r => r.StatusCode == HttpStatusCode.Conflict);
            (await CodigoAsync(perdedora)).Should().Be("notas.conflito-de-edicao");
            var nota = await NotaAsync(c);
            nota.Versao.Should().Be(2);
            nota.Texto.Should().BeOneOf("texto A", "texto B");
        }

        [Fact, DisplayName("10: edição × regeneração simultâneas (barreira após a leitura): uma vence, a outra 409, nunca 500")]
        public async Task EdicaoContraRegeneracao()
        {
            var c = await CenaAsync();
            GitLabLe();
            _barreira.Armada = true;
            var sessaoA = await SessaoAsync(_ligada, c.Membro);
            var sessaoB = await SessaoAsync(_ligada, c.Aprovador);

            var respostas = await Task.WhenAll(
                EnviarAsync(_ligada, HttpMethod.Put, Fatia(c), sessaoA, Corpo("texto editado")),
                EnviarAsync(_ligada, HttpMethod.Post, Fatia(c) + "/regenerar", sessaoB));

            respostas.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.NoContent, HttpStatusCode.Conflict]);
            (await CodigoAsync(respostas.Single(r => r.StatusCode == HttpStatusCode.Conflict))).Should().Be("notas.conflito-de-edicao");
            (await NotaAsync(c)).Versao.Should().Be(2);
        }
    }
}
