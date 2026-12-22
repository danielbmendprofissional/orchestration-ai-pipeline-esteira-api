using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aguardando;
using Esteira.Application.Aguardando.Email;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Aguardando;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Entregas;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Esteira.Integration.Tests.Aguardando
{
    // E3b.4, critérios 11 a 15 com PostgreSQL real: tabela de envios (índice único), corrida entre duas passadas e o hotfix pronto sem usuário.
    [Trait("Fatia", "E3b")]
    public sealed class AvisoPorEmailBancoE3bTests(ApiDeTeste api, InfraestruturaFixture infra) : IClassFixture<ApiDeTeste>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static readonly Guid AppPublica = Guid.NewGuid();

        private static string Sub(string p) => $"sub-{p}-{Guid.NewGuid():N}";

        private sealed class Opcoes : IOpcoesDoAviso
        {
            public bool Ligada => true;
            public int IntervaloMinutos => 5;
            public int Tentativas => 3;
            public string? UrlPublica => "https://esteira.exemplo";
        }

        private sealed class EnviadorContador : IEnviadorDeEmail
        {
            public readonly List<string> Para = [];
            public Func<Result> Resposta = Result.Sucesso;

            public Task<Result> EnviarAsync(string destinatario, EmailMontado email, CancellationToken ct = default)
            {
                lock (Para) Para.Add(destinatario);
                return Task.FromResult(Resposta());
            }
        }

        private sealed class SoEstas(IPessoasParaAvisoQuery inner, params string[] subs) : IPessoasParaAvisoQuery
        {
            public async Task<IReadOnlyList<PessoaParaAviso>> ListarAsync(CancellationToken ct = default)
                => [.. (await inner.ListarAsync(ct)).Where(p => subs.Contains(p.Sub))];
        }

        // As duas passadas leem "ainda não enviado" antes de qualquer uma reservar: a corrida vai toda para o índice único.
        private sealed class BarreiraNoObter(IEnvioDeAvisoRepositorio inner, Barrier barreira) : IEnvioDeAvisoRepositorio
        {
            public async Task<EnvioDeAviso?> ObterAsync(string sub, string itemId, CancellationToken ct = default)
            {
                var r = await inner.ObterAsync(sub, itemId, ct);
                await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(20), ct), ct);
                return r;
            }

            public Task<bool> ReservarAsync(string sub, string itemId, string tipo, Guid aplicacaoId, ResultadoDoEnvio inicial, DateTime em, CancellationToken ct = default)
                => inner.ReservarAsync(sub, itemId, tipo, aplicacaoId, inicial, em, ct);

            public Task<bool> ReservarNovaTentativaAsync(string sub, string itemId, int tentativasAtuais, DateTime em, CancellationToken ct = default)
                => inner.ReservarNovaTentativaAsync(sub, itemId, tentativasAtuais, em, ct);

            public Task DevolverTentativaAsync(string sub, string itemId, int tentativasAtuais, CancellationToken ct = default)
                => inner.DevolverTentativaAsync(sub, itemId, tentativasAtuais, ct);

            public Task MarcarAsync(string sub, string itemId, ResultadoDoEnvio resultado, DateTime em, CancellationToken ct = default)
                => inner.MarcarAsync(sub, itemId, resultado, em, ct);

            public Task DesfazerAsync(string sub, string itemId, CancellationToken ct = default) => inner.DesfazerAsync(sub, itemId, ct);
        }

        private static CandidatoDeItem Qa(string entrega)
            => new(SecaoDaCaixa.Decisoes, "aprovar-etapa", entrega, "qa", AppPublica, "Aprovar QA", $"Entrega {entrega}", "contexto", ["ev"], T0,
                PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.AprovarEtapa, ["aprovar"], null);

        private static MontadorDaCaixa MontadorFalso(params CandidatoDeItem[] candidatos)
        {
            var apps = Substitute.For<IPainelAplicacaoQuery>();
            apps.ListarVisiveisAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(_ => (IReadOnlyList<AplicacaoNoPainel>)[new AplicacaoNoPainel(AppPublica, "App", "AP", "g", 1, "g/ws", [])]);
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            acesso.ResolverIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(1L);
            acesso.PapeisAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<PapelAplicacao>)[PapelAplicacao.AprovadorTecnico]);
            var fonte = Substitute.For<IFonteDeItens>();
            fonte.ListarAsync(Arg.Any<ContextoDaCaixa>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<CandidatoDeItem>)candidatos);
            return new MontadorDaCaixa(apps, acesso, [fonte], TimeProvider.System);
        }

        private async Task<(string Com, string Sem, string SemPessoa)> PessoasAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var (com, sem, semPessoa) = (Sub("com"), Sub("sem"), Sub("nunca"));
            await using var ctx = ContextoDoCadastro.Novo(infra);
            ctx.Add(PessoaEntity.Criar(com, "Ana", $"{com}@exemplo.com", T0));
            ctx.Add(PessoaEntity.Criar(sem, "Bia", "", T0));
            foreach (var s in new[] { com, sem, semPessoa })
                ctx.Add(PapelAplicacaoEntity.Criar(c.Aplicacao.Id, s, PapelAplicacao.AprovadorTecnico));
            await ctx.SaveChangesAsync(Ct);
            return (com, sem, semPessoa);
        }

        [Fact, DisplayName("14: a lista do job traz quem tem papel, com o e-mail guardado no login; sem Pessoa ou sem e-mail, vazio")]
        public async Task PessoasComPapel()
        {
            var (com, sem, semPessoa) = await PessoasAsync();
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);

            var lista = await new PessoasParaAvisoQuery(leitura).ListarAsync(Ct);

            lista.Should().Contain(p => p.Sub == com && p.Email == $"{com}@exemplo.com");
            lista.Should().Contain(p => p.Sub == sem && string.IsNullOrEmpty(p.Email));
            lista.Should().Contain(p => p.Sub == semPessoa && string.IsNullOrEmpty(p.Email));
            lista.Count(p => p.Sub == com).Should().Be(1, because: "uma linha por pessoa, mesmo com papel em várias Aplicações");
        }

        [Fact, DisplayName("12/13: o repositório grava a reserva uma vez; a segunda recebe false (violação do índice único traduzida), nunca exceção")]
        public async Task ReservaUnica()
        {
            var sub = Sub("r");
            await using var a = ContextoDoCadastro.Novo(infra);
            await using var b = ContextoDoCadastro.Novo(infra);

            (await new EnvioDeAvisoRepositorio(a).ReservarAsync(sub, "aprovar-etapa:x:qa", "aprovar-etapa", AppPublica, ResultadoDoEnvio.Falhou, T0, Ct)).Should().BeTrue();
            (await new EnvioDeAvisoRepositorio(b).ReservarAsync(sub, "aprovar-etapa:x:qa", "aprovar-etapa", AppPublica, ResultadoDoEnvio.Falhou, T0, Ct)).Should().BeFalse();

            var linha = await new EnvioDeAvisoRepositorio(a).ObterAsync(sub, "aprovar-etapa:x:qa", Ct);
            linha.Should().Be(new EnvioDeAviso(sub, "aprovar-etapa:x:qa", ResultadoDoEnvio.Falhou, 1));
        }

        [Fact, DisplayName("15: nova tentativa só vale se a linha ainda está na tentativa lida; marcar e desfazer respeitam o estado")]
        public async Task TentativasEDesfazer()
        {
            var sub = Sub("t");
            const string item = "aprovar-etapa:y:qa";
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var repo = new EnvioDeAvisoRepositorio(ctx);
            await repo.ReservarAsync(sub, item, "aprovar-etapa", AppPublica, ResultadoDoEnvio.Falhou, T0, Ct);

            (await repo.ReservarNovaTentativaAsync(sub, item, 1, T0, Ct)).Should().BeTrue();
            (await repo.ReservarNovaTentativaAsync(sub, item, 1, T0, Ct)).Should().BeFalse(because: "outra passada já gastou a tentativa");
            (await repo.ObterAsync(sub, item, Ct))!.Tentativas.Should().Be(2);

            await repo.DevolverTentativaAsync(sub, item, 1, Ct);
            (await repo.ObterAsync(sub, item, Ct))!.Tentativas.Should().Be(1, because: "Smtp sem configuração devolve a tentativa gasta");
            await repo.DevolverTentativaAsync(sub, item, 1, Ct);
            (await repo.ObterAsync(sub, item, Ct))!.Tentativas.Should().Be(1, because: "só devolve se a linha ainda está na tentativa gasta");
            (await repo.ReservarNovaTentativaAsync(sub, item, 1, T0, Ct)).Should().BeTrue();

            await repo.MarcarAsync(sub, item, ResultadoDoEnvio.Enviado, T0, Ct);
            (await repo.ObterAsync(sub, item, Ct))!.Resultado.Should().Be(ResultadoDoEnvio.Enviado);
            await repo.DesfazerAsync(sub, item, Ct);
            (await repo.ObterAsync(sub, item, Ct)).Should().NotBeNull(because: "só se desfaz a reserva que ainda é `falhou`");

            var outro = "aprovar-etapa:z:qa";
            await repo.ReservarAsync(sub, outro, "aprovar-etapa", AppPublica, ResultadoDoEnvio.Falhou, T0, Ct);
            await repo.DesfazerAsync(sub, outro, Ct);
            (await repo.ObterAsync(sub, outro, Ct)).Should().BeNull();
        }

        [Fact, DisplayName("13: duas passadas simultâneas para o mesmo item e pessoa: um e-mail só, a outra pula, sem erro")]
        public async Task CorridaEntreDuasPassadas()
        {
            var (com, _, _) = await PessoasAsync();
            var item = Qa($"corrida-{Guid.NewGuid():N}");
            var enviador = new EnviadorContador();
            var barreira = new Barrier(2);

            async Task<ResumoDaPassada> Passada()
            {
                await using var escrita = ContextoDoCadastro.Novo(infra);
                await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
                var emissor = new EmissorDeAvisos(
                    MontadorFalso(item), new SoEstas(new PessoasParaAvisoQuery(leitura), com), new BarreiraNoObter(new EnvioDeAvisoRepositorio(escrita), barreira),
                    enviador, new Opcoes(), TimeProvider.System, NullLogger<EmissorDeAvisos>.Instance);
                return await emissor.ExecutarAsync(Ct);
            }

            var resumos = await Task.WhenAll(Task.Run(Passada, Ct), Task.Run(Passada, Ct));

            enviador.Para.Should().ContainSingle().Which.Should().Be($"{com}@exemplo.com");
            resumos.Sum(r => r.Enviados).Should().Be(1);

            await using var conferencia = ContextoDoCadastro.Novo(infra);
            (await new EnvioDeAvisoRepositorio(conferencia).ObterAsync(com, item.Id, Ct))!.Resultado.Should().Be(ResultadoDoEnvio.Enviado);
        }

        [Fact, DisplayName("14: sem e-mail grava sem-email no banco e não envia; passada seguinte não repete")]
        public async Task SemEmailNoBanco()
        {
            var (_, sem, _) = await PessoasAsync();
            var item = Qa($"semmail-{Guid.NewGuid():N}");
            var enviador = new EnviadorContador();

            for (var i = 0; i < 2; i++)
            {
                await using var escrita = ContextoDoCadastro.Novo(infra);
                await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
                await new EmissorDeAvisos(MontadorFalso(item), new SoEstas(new PessoasParaAvisoQuery(leitura), sem), new EnvioDeAvisoRepositorio(escrita),
                    enviador, new Opcoes(), TimeProvider.System, NullLogger<EmissorDeAvisos>.Instance).ExecutarAsync(Ct);
            }

            enviador.Para.Should().BeEmpty();
            await using var conferencia = ContextoDoCadastro.Novo(infra);
            (await new EnvioDeAvisoRepositorio(conferencia).ObterAsync(sem, item.Id, Ct))!.Resultado.Should().Be(ResultadoDoEnvio.SemEmail);
        }

        // Hotfix pronto: o job roda sem sessão. A leitura da E3c recebe a pessoa dona da caixa e o item aparece (e-mail incluído).
        [Fact, DisplayName("11: o hotfix pronto entra na caixa da pessoa mesmo sem usuário na requisição (como no job)")]
        public async Task HotfixProntoSemUsuario()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var membro = Sub("m");
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
                app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
                ctx.Add(PapelAplicacaoEntity.Criar(app.Id, membro, PapelAplicacao.Membro));
                await ctx.SaveChangesAsync(Ct);
                var pedido = PedidoDeHotfixEntity.Criar(app, c.Projetos[0], 77, "Motivo 77", ExecutorDoHotfix.Humano, c.Pessoa, T0).Value;
                await new PedidoDeHotfixRepositorio(ctx).AdicionarAsync(pedido, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            using var host = api.WithWebHostBuilder(b =>
            {
                foreach (var f in new[] { "P1", "E1a", "E1b", "E1c", "A1", "E3", "E3c", "E3b" })
                    b.UseSetting($"Features:{f}", "true");
                b.UseSetting("GitLab:Url", "https://gitlab.exemplo.com");
                b.ConfigureTestServices(s =>
                {
                    var gitlab = Substitute.For<IGitLab>();
                    gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                        .Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([new IssueGitLabDto(77, "Hotfix: x", "opened", ["ready-for-human"])]));
                    gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                        .Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([new MergeRequestGitLabDto(77, "Corrige", "merged", "hotfix/x", "#77", "success")]));
                    s.RemoveAll<IGitLab>();
                    s.AddSingleton(gitlab);
                });
            });
            using var escopo = host.Services.CreateScope();

            var itens = await escopo.ServiceProvider.GetRequiredService<MontadorDaCaixa>().MontarAsync(membro, false, null, Ct);

            itens.Should().Contain(i => i.Id == $"hotfix-pronto:{c.Aplicacao.PublicId}:77" && i.Secao == "decisoes");
        }
    }
}
