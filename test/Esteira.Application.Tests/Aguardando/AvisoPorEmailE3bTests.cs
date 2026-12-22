using System.Collections.Concurrent;
using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aguardando;
using Esteira.Application.Aguardando.Email;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Cache;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Messaging;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Esteira.Application.Tests.Aguardando
{
    // E3b.4, critérios 11, 12, 14, 15, 16 e 20: o aviso por e-mail das Decisões (uma passada do job).
    [Trait("Fatia", "E3b")]
    public class AvisoPorEmailE3bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime Agora = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        private static readonly Guid AppId = Guid.NewGuid();

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(Agora);
        }

        private sealed class Opcoes(int tentativas = 3) : IOpcoesDoAviso
        {
            public bool Ligada => true;
            public int IntervaloMinutos => 5;
            public int Tentativas => tentativas;
            public string? UrlPublica => "https://esteira.exemplo";
        }

        // Repositório em memória com a mesma semântica do de verdade: reservar só grava a primeira vez.
        private sealed class EnviosEmMemoria : IEnvioDeAvisoRepositorio
        {
            public readonly ConcurrentDictionary<(string, string), EnvioDeAviso> Linhas = new();

            public Task<EnvioDeAviso?> ObterAsync(string sub, string itemId, CancellationToken ct = default)
                => Task.FromResult(Linhas.TryGetValue((sub, itemId), out var l) ? l : null);

            public Task<bool> ReservarAsync(string sub, string itemId, string tipo, Guid aplicacaoId, ResultadoDoEnvio inicial, DateTime em, CancellationToken ct = default)
                => Task.FromResult(Linhas.TryAdd((sub, itemId), new EnvioDeAviso(sub, itemId, inicial, 1)));

            public Task<bool> ReservarNovaTentativaAsync(string sub, string itemId, int tentativasAtuais, DateTime em, CancellationToken ct = default)
            {
                var atual = Linhas[(sub, itemId)];
                return Task.FromResult(Linhas.TryUpdate((sub, itemId), atual with { Tentativas = tentativasAtuais + 1 }, atual with { Tentativas = tentativasAtuais }));
            }

            public Task DevolverTentativaAsync(string sub, string itemId, int tentativasAtuais, CancellationToken ct = default)
            {
                var atual = Linhas[(sub, itemId)];
                Linhas.TryUpdate((sub, itemId), atual with { Tentativas = tentativasAtuais }, atual with { Tentativas = tentativasAtuais + 1 });
                return Task.CompletedTask;
            }

            public Task MarcarAsync(string sub, string itemId, ResultadoDoEnvio resultado, DateTime em, CancellationToken ct = default)
            {
                Linhas[(sub, itemId)] = Linhas[(sub, itemId)] with { Resultado = resultado };
                return Task.CompletedTask;
            }

            public Task DesfazerAsync(string sub, string itemId, CancellationToken ct = default)
            {
                Linhas.TryRemove((sub, itemId), out _);
                return Task.CompletedTask;
            }
        }

        private sealed class EnviadorFalso : IEnviadorDeEmail
        {
            public readonly List<(string Para, EmailMontado Email)> Enviados = [];
            public Func<Result> Resposta = Result.Sucesso;

            public Task<Result> EnviarAsync(string destinatario, EmailMontado email, CancellationToken ct = default)
            {
                Enviados.Add((destinatario, email));
                return Task.FromResult(Resposta());
            }
        }

        private sealed class Cenario
        {
            public readonly Dictionary<string, List<CandidatoDeItem>> PorPessoa = [];
            public readonly List<PessoaParaAviso> Pessoas = [];
            public readonly EnviosEmMemoria Envios = new();
            public readonly EnviadorFalso Enviador = new();
            public int Tentativas = 3;

            public EmissorDeAvisos Emissor()
            {
                var apps = Substitute.For<IPainelAplicacaoQuery>();
                apps.ListarVisiveisAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                    .Returns(_ => (IReadOnlyList<AplicacaoNoPainel>)[new AplicacaoNoPainel(AppId, "App", "AP", "g", 1, "g/ws", [])]);
                var acesso = Substitute.For<IAcessoAplicacaoQuery>();
                acesso.ResolverIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(1L);
                acesso.PapeisAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns((IReadOnlyList<PapelAplicacao>)[PapelAplicacao.AprovadorTecnico]);
                var fonte = Substitute.For<IFonteDeItens>();
                fonte.ListarAsync(Arg.Any<ContextoDaCaixa>(), Arg.Any<CancellationToken>())
                    .Returns(ci => (IReadOnlyList<CandidatoDeItem>)(PorPessoa.TryGetValue(ci.Arg<ContextoDaCaixa>().Sub, out var l) ? [.. l] : []));
                var pessoas = Substitute.For<IPessoasParaAvisoQuery>();
                pessoas.ListarAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<PessoaParaAviso>)[.. Pessoas]);

                return new EmissorDeAvisos(
                    new MontadorDaCaixa(apps, acesso, [fonte], new RelogioFixo()), pessoas, Envios, Enviador, new Opcoes(Tentativas),
                    new RelogioFixo(), NullLogger<EmissorDeAvisos>.Instance);
            }
        }

        private static CandidatoDeItem Qa(string entrega = "e1", string contexto = "Entrega X no QA", SecaoDaCaixa secao = SecaoDaCaixa.Decisoes)
            => new(secao, "aprovar-etapa", entrega, "qa", AppId, "Aprovar QA", $"Entrega {entrega}", contexto, ["Gate verde"], Agora.AddHours(-1),
                PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.AprovarEtapa, ["aprovar", "reprovar"], null);

        private static Cenario ComUma(string email = "ana@exemplo.com")
        {
            var c = new Cenario();
            c.Pessoas.Add(new PessoaParaAviso("sub-ana", email));
            c.PorPessoa["sub-ana"] = [Qa()];
            return c;
        }

        [Fact, DisplayName("11: Decisão nova para pessoa com e-mail: envia título, contexto e um único link, e grava o envio")]
        public async Task EnviaEGrava()
        {
            var c = ComUma();

            var r = await c.Emissor().ExecutarAsync(Ct);

            r.Enviados.Should().Be(1);
            var (para, email) = c.Enviador.Enviados.Should().ContainSingle().Subject;
            para.Should().Be("ana@exemplo.com");
            email.Assunto.Should().Be("[Esteira] Aprovar QA · Entrega e1");
            email.Texto.Should().Contain("Entrega X no QA");
            email.Link.Should().Be("https://esteira.exemplo/aguardando#item=aprovar-etapa:e1:qa");
            c.Envios.Linhas[("sub-ana", "aprovar-etapa:e1:qa")].Resultado.Should().Be(ResultadoDoEnvio.Enviado);
        }

        [Fact, DisplayName("12: e-mail já enviado para a mesma pessoa e item não sai de novo, mesmo que o estado oscile")]
        public async Task NaoRepete()
        {
            var c = ComUma();
            var emissor = c.Emissor();
            await emissor.ExecutarAsync(Ct);

            await emissor.ExecutarAsync(Ct);
            c.PorPessoa["sub-ana"] = [];
            await emissor.ExecutarAsync(Ct);
            c.PorPessoa["sub-ana"] = [Qa()];
            await emissor.ExecutarAsync(Ct);

            c.Enviador.Enviados.Should().HaveCount(1);
        }

        [Fact, DisplayName("14: pessoa sem e-mail: grava sem-email, não envia, e segue para a próxima pessoa")]
        public async Task SemEmail()
        {
            var c = ComUma(email: "");
            c.Pessoas.Add(new PessoaParaAviso("sub-bia", "bia@exemplo.com"));
            c.PorPessoa["sub-bia"] = [Qa("e2")];
            var emissor = c.Emissor();

            var r = await emissor.ExecutarAsync(Ct);
            await emissor.ExecutarAsync(Ct);

            r.SemEmail.Should().Be(1);
            c.Envios.Linhas[("sub-ana", "aprovar-etapa:e1:qa")].Resultado.Should().Be(ResultadoDoEnvio.SemEmail);
            c.Enviador.Enviados.Should().ContainSingle().Which.Para.Should().Be("bia@exemplo.com");
        }

        [Fact, DisplayName("15: falha de envio: registra falhou e tenta de novo em até 3 passadas, sem derrubar")]
        public async Task FalhaComTresTentativas()
        {
            var c = ComUma();
            c.Enviador.Resposta = () => Result.Falha(new Erro("email.falha-no-envio", "x", TipoErro.Unavailable));
            var emissor = c.Emissor();

            for (var i = 0; i < 5; i++)
                await emissor.ExecutarAsync(Ct);

            c.Enviador.Enviados.Should().HaveCount(3);
            var linha = c.Envios.Linhas[("sub-ana", "aprovar-etapa:e1:qa")];
            linha.Resultado.Should().Be(ResultadoDoEnvio.Falhou);
            linha.Tentativas.Should().Be(3);
        }

        [Fact, DisplayName("15: a nova tentativa que dá certo vira enviado e para de repetir")]
        public async Task TentativaQueDaCerto()
        {
            var c = ComUma();
            var chamadas = 0;
            c.Enviador.Resposta = () => ++chamadas == 1 ? Result.Falha(new Erro("email.falha-no-envio", "x", TipoErro.Unavailable)) : Result.Sucesso();
            var emissor = c.Emissor();

            for (var i = 0; i < 4; i++)
                await emissor.ExecutarAsync(Ct);

            c.Enviador.Enviados.Should().HaveCount(2);
            c.Envios.Linhas[("sub-ana", "aprovar-etapa:e1:qa")].Resultado.Should().Be(ResultadoDoEnvio.Enviado);
        }

        [Fact, DisplayName("20: Smtp:Host ausente numa nova tentativa devolve a tentativa: o aviso ainda sai quando o SMTP volta")]
        public async Task SmtpNaoConfiguradoNaNovaTentativaNaoGastaTentativa()
        {
            var c = ComUma();
            c.Enviador.Resposta = () => Result.Falha(new Erro("email.falha-no-envio", "x", TipoErro.Unavailable));
            var emissor = c.Emissor();
            await emissor.ExecutarAsync(Ct);

            c.Enviador.Resposta = () => Result.Falha(new Erro("email.smtp-nao-configurado", "x", TipoErro.Failure));
            for (var i = 0; i < 4; i++)
                await emissor.ExecutarAsync(Ct);

            c.Envios.Linhas[("sub-ana", "aprovar-etapa:e1:qa")].Tentativas.Should().Be(1);

            c.Enviador.Resposta = Result.Sucesso;
            await emissor.ExecutarAsync(Ct);
            c.Envios.Linhas[("sub-ana", "aprovar-etapa:e1:qa")].Resultado.Should().Be(ResultadoDoEnvio.Enviado);
        }

        [Fact, DisplayName("20: Smtp:Host ausente não conta como tentativa: nada gravado, motivo uma vez por passada, e tenta de novo na seguinte")]
        public async Task SmtpNaoConfigurado()
        {
            var c = ComUma();
            c.PorPessoa["sub-ana"] = [Qa("e1"), Qa("e2")];
            c.Enviador.Resposta = () => Result.Falha(new Erro("email.smtp-nao-configurado", "x", TipoErro.Failure));
            var emissor = c.Emissor();

            var r1 = await emissor.ExecutarAsync(Ct);
            var r2 = await emissor.ExecutarAsync(Ct);
            var r3 = await emissor.ExecutarAsync(Ct);
            var r4 = await emissor.ExecutarAsync(Ct);

            new[] { r1, r2, r3, r4 }.Should().OnlyContain(r => r.SmtpNaoConfigurado);
            c.Enviador.Enviados.Should().HaveCount(4, because: "uma tentativa por passada, sem esgotar as 3 tentativas");
            c.Envios.Linhas.Should().BeEmpty();

            c.Enviador.Resposta = Result.Sucesso;
            await emissor.ExecutarAsync(Ct);
            c.Envios.Linhas.Values.Should().OnlyContain(l => l.Resultado == ResultadoDoEnvio.Enviado).And.HaveCount(2);
        }

        [Fact, DisplayName("16: o e-mail não tem botão, formulário nem token: só o link que abre a folha")]
        public async Task SemBotaoNemToken()
        {
            var c = ComUma();
            c.PorPessoa["sub-ana"] = [Qa(contexto: "<script>alert(1)</script>")];

            await c.Emissor().ExecutarAsync(Ct);

            var email = c.Enviador.Enviados.Single().Email;
            email.Html.Should().NotContainEquivalentOf("<button").And.NotContainEquivalentOf("<form").And.NotContain("<script>")
                .And.NotContainEquivalentOf("token");
            email.Texto.Should().NotContainEquivalentOf("token");
            System.Text.RegularExpressions.Regex.Matches(email.Html, "href=").Should().HaveCount(1);
            email.Link.Should().NotContain("?");
        }

        [Fact, DisplayName("11: só as Decisões vão por e-mail; Para corrigir e Para acompanhar ficam só na caixa")]
        public async Task SoDecisoes()
        {
            var c = ComUma();
            c.PorPessoa["sub-ana"] = [Qa("e1", secao: SecaoDaCaixa.ParaCorrigir), Qa("e2", secao: SecaoDaCaixa.ParaAcompanhar)];

            await c.Emissor().ExecutarAsync(Ct);

            c.Enviador.Enviados.Should().BeEmpty();
            c.Envios.Linhas.Should().BeEmpty();
        }

        [Fact, DisplayName("13: se a reserva é de outra passada, esta pula sem enviar")]
        public async Task ReservaPerdidaPula()
        {
            var c = ComUma();
            // a outra passada já gastou a tentativa seguinte: a leitura desta (1) está velha e a troca falha
            var velho = Substitute.For<IEnvioDeAvisoRepositorio>();
            velho.ObterAsync("sub-ana", "aprovar-etapa:e1:qa", Arg.Any<CancellationToken>()).Returns(new EnvioDeAviso("sub-ana", "aprovar-etapa:e1:qa", ResultadoDoEnvio.Falhou, 1));
            velho.ReservarNovaTentativaAsync(default!, default!, default, default, default).ReturnsForAnyArgs(false);

            var apps = Substitute.For<IPainelAplicacaoQuery>();
            apps.ListarVisiveisAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(_ => (IReadOnlyList<AplicacaoNoPainel>)[new AplicacaoNoPainel(AppId, "App", "AP", "g", 1, "g/ws", [])]);
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            acesso.ResolverIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(1L);
            acesso.PapeisAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<PapelAplicacao>)[PapelAplicacao.AprovadorTecnico]);
            var fonte = Substitute.For<IFonteDeItens>();
            fonte.ListarAsync(Arg.Any<ContextoDaCaixa>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<CandidatoDeItem>)[Qa()]);
            var pessoas = Substitute.For<IPessoasParaAvisoQuery>();
            pessoas.ListarAsync(Arg.Any<CancellationToken>()).Returns((IReadOnlyList<PessoaParaAviso>)[new PessoaParaAviso("sub-ana", "ana@exemplo.com")]);
            var emissor = new EmissorDeAvisos(new MontadorDaCaixa(apps, acesso, [fonte], new RelogioFixo()), pessoas, velho, c.Enviador, new Opcoes(),
                new RelogioFixo(), NullLogger<EmissorDeAvisos>.Instance);

            await emissor.ExecutarAsync(Ct);

            c.Enviador.Enviados.Should().BeEmpty();
        }

        // Hotfix pronto: o job roda sem usuário; a leitura da E3c recebe a pessoa dona da caixa (sem duplicar a regra).
        [Fact, DisplayName("11: o hotfix pronto é lido com a pessoa da caixa, não com o usuário da requisição")]
        public async Task HotfixLidoComAPessoa()
        {
            var mediator = Substitute.For<ISender>();
            mediator.Send(Arg.Any<ListarHotfixesQuery>(), Arg.Any<CancellationToken>())
                .Returns(Result<ListaDeHotfixesDto>.Sucesso(new ListaDeHotfixesDto([], [])));
            var pedidos = Substitute.For<IPedidosDeHotfixQuery>();
            pedidos.ListarAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<PedidoDaLista>)[]);
            var cache = Substitute.For<ICacheService>();
            cache.ObterOuCriarAsync(Arg.Any<string>(), Arg.Any<Func<Task<ListaDeHotfixesDto>>>(), Arg.Any<TimeSpan>(), Arg.Any<Func<ListaDeHotfixesDto, bool>?>())
                .Returns(ci => ci.Arg<Func<Task<ListaDeHotfixesDto>>>()());
            var fonte = new FonteDeHotfixPronto(mediator, pedidos, cache, new RelogioFixo());

            await fonte.ListarAsync(new ContextoDaCaixa([new AplicacaoNoPainel(AppId, "App", "AP", "g", 1, "g/ws", [])], "sub-ana", false), Ct);

            await mediator.Received(1).Send(
                Arg.Is<ListarHotfixesQuery>(q => q.AplicacaoId == AppId && q.Leitor != null && q.Leitor.Sub == "sub-ana" && !q.Leitor.EhMor),
                Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("job: com Features:E3b desligada a passada não faz nada; passada que falha não derruba o host")]
        public async Task ServicoRespeitaAFlagENaoCai()
        {
            var ligada = new Opcoes();
            var desligada = Substitute.For<IOpcoesDoAviso>();
            desligada.Ligada.Returns(false);
            desligada.IntervaloMinutos.Returns(5);
            var pessoas = Substitute.For<IPessoasParaAvisoQuery>();
            pessoas.ListarAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<PessoaParaAviso>>(_ => throw new InvalidOperationException("banco fora"));

            var apps = Substitute.For<IPainelAplicacaoQuery>();
            var emissor = new EmissorDeAvisos(new MontadorDaCaixa(apps, Substitute.For<IAcessoAplicacaoQuery>(), [], new RelogioFixo()), pessoas,
                new EnviosEmMemoria(), new EnviadorFalso(), ligada, new RelogioFixo(), NullLogger<EmissorDeAvisos>.Instance);
            var escopos = new ServiceCollection().AddScoped(_ => emissor).AddScoped<IOpcoesDoAviso>(_ => desligada).BuildServiceProvider();
            using var servico = new AvisoPorEmailService(escopos.GetRequiredService<IServiceScopeFactory>(), NullLogger<AvisoPorEmailService>.Instance);

            await servico.StartAsync(Ct);
            await Task.Delay(300, Ct);
            await pessoas.DidNotReceive().ListarAsync(Arg.Any<CancellationToken>());

            var escopos2 = new ServiceCollection().AddScoped(_ => emissor).AddScoped<IOpcoesDoAviso>(_ => ligada).BuildServiceProvider();
            using var servico2 = new AvisoPorEmailService(escopos2.GetRequiredService<IServiceScopeFactory>(), NullLogger<AvisoPorEmailService>.Instance);
            await servico2.StartAsync(Ct);
            await Task.Delay(300, Ct);

            servico2.ExecuteTask!.IsFaulted.Should().BeFalse();
            await pessoas.Received(1).ListarAsync(Arg.Any<CancellationToken>());
            await servico.StopAsync(Ct);
            await servico2.StopAsync(Ct);
        }
    }
}
