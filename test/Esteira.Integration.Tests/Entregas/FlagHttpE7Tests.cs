using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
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
    // E7.4 (critérios 14, 16 e 20) na borda HTTP, com PostgreSQL real: POST /api/v1/aplicacoes/{id}/fatias/{codigo}/flag/desligar|reaplicar, papéis,
    // Features:E7 e o que gravam (flag, Fatia, Ação AplicarFlags); e a autoaprovação da Liberação (quem abriu o Fluxo).
    [Trait("Fatia", "E7")]
    [Collection("LeitorDeFlags")] // E7.6: o leitor de divergência e as Ações ler-flags são globais (banco e filas divididos); estes testes não rodam em paralelo entre si
    public sealed class FlagHttpE7Tests : IClassFixture<ApiDeTeste>
    {
        private const string Motivo = "O usuario reportou erro no pagamento";
        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public FlagHttpE7Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            GitLabDaLiberacaoFalso.Configurar(_gitlab);
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string e7) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E7", e7);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IGitLab>();
                s.AddSingleton(_gitlab);
            });
        });

        private sealed record Cena(ExcecoesHttp.Cenario Base, string Negocio);

        private static string Desligar(Cena c, string fatia = "B2") => $"/api/v1/aplicacoes/{c.Base.AplicacaoId}/fatias/{fatia}/flag/desligar";

        private static string Reaplicar(Cena c, string fatia = "B2") => $"/api/v1/aplicacoes/{c.Base.AplicacaoId}/fatias/{fatia}/flag/reaplicar";

        // B2 já liberada no cluster (flag ligado e aplicado) numa Entrega publicada; um Aprovador de negócio na Aplicação.
        private async Task<Cena> CenaAsync(bool liberada = true, EstadoDoFlag estadoDoFlag = EstadoDoFlag.Aplicado)
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var negocio = $"sub-n-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, negocio, PapelAplicacao.AprovadorNegocio));
            ctx.Add(PessoaEntity.Criar(negocio, "Negocio", $"{negocio}@x.com", Agora));
            ctx.Add(PessoaEntity.Criar(c.Publicador, "Publicador", $"{c.Publicador}@x.com", Agora));
            var lib = LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B2", semFlag: false, Agora);
            if (liberada)
            {
                lib.Decidir("sub-0", "Outro", Agora).IsSuccess.Should().BeTrue();
                lib.MarcarLiberada(Agora).IsSuccess.Should().BeTrue();
                var flag = FlagDoAmbienteEntity.Criar(c.Pipeline.Projeto.Id, "B2", true, "sub-0", Agora);
                if (estadoDoFlag == EstadoDoFlag.Aplicado)
                    flag.MarcarAplicado(Agora);
                else if (estadoDoFlag == EstadoDoFlag.Falhou)
                    flag.MarcarFalhou(Agora);
                ctx.Add(flag);
            }
            ctx.Add(lib);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9001, Agora).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            return new Cena(c, negocio);
        }

        private async Task<(FlagDoAmbienteEntity Flag, LiberacaoDaFatiaEntity Liberacao, List<AcaoBotEntity> Acoes)> EstadoAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var flag = await ctx.Set<FlagDoAmbienteEntity>().AsNoTracking().SingleAsync(f => f.ProjetoId == c.Base.Pipeline.Projeto.Id && f.CodigoFatia == "B2", Ct);
            var lib = await ctx.Set<LiberacaoDaFatiaEntity>().AsNoTracking().SingleAsync(l => l.AplicacaoId == c.Base.Id && l.CodigoFatia == "B2", Ct);
            var acoes = await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.AplicacaoId == c.Base.Id && a.Tipo == TipoAcaoBot.AplicarFlags).ToListAsync(Ct);
            return (flag, lib, acoes);
        }

        [Fact, DisplayName("14: Features:E7 desligada: Desligar e Reaplicar respondem 404 e nada muda")]
        public async Task Desligada()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_desligada, c.Negocio);

            var desligar = await EnviarAsync(_desligada, HttpMethod.Post, Desligar(c), sessao, new { motivo = Motivo });
            var reaplicar = await EnviarAsync(_desligada, HttpMethod.Post, Reaplicar(c), sessao, null);

            desligar.StatusCode.Should().Be(HttpStatusCode.NotFound);
            reaplicar.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await EstadoAsync(c)).Flag.Ligado.Should().BeTrue();
        }

        [Fact, DisplayName("14: sem papel na Aplicação (ou Aplicação inexistente) 404; Membro e Aprovador técnico 403; nada muda")]
        public async Task Papeis()
        {
            var c = await CenaAsync();

            var semPapel = await EnviarAsync(_ligada, HttpMethod.Post, Desligar(c), await SessaoAsync(_ligada, "sub-ninguem"), new { motivo = Motivo });
            var inexistente = await EnviarAsync(_ligada, HttpMethod.Post, $"/api/v1/aplicacoes/{Guid.NewGuid()}/fatias/B2/flag/desligar", await SessaoAsync(_ligada, c.Negocio), new { motivo = Motivo });
            var membro = await EnviarAsync(_ligada, HttpMethod.Post, Desligar(c), await SessaoAsync(_ligada, c.Base.Membro), new { motivo = Motivo });
            var tecnico = await EnviarAsync(_ligada, HttpMethod.Post, Reaplicar(c), await SessaoAsync(_ligada, c.Base.Aprovador), null);

            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            inexistente.StatusCode.Should().Be(HttpStatusCode.NotFound);
            membro.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            tecnico.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            var (flag, lib, acoes) = await EstadoAsync(c);
            (flag.Ligado, lib.Estado, acoes.Count).Should().Be((true, EstadoLiberacao.Liberada, 0));
        }

        [Fact, DisplayName("14: sem motivo, 400 flag.motivo-obrigatorio")]
        public async Task SemMotivo()
        {
            var c = await CenaAsync();

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Desligar(c), await SessaoAsync(_ligada, c.Negocio), new { motivo = "  " });

            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodigoAsync(r)).Should().Be("flag.motivo-obrigatorio");
            (await EstadoAsync(c)).Flag.Ligado.Should().BeTrue();
        }

        [Theory, DisplayName("14: Aprovador de negócio e Publicador desligam: 202, flag Ligado=false e aplicando, Fatia aguardando, Ação AplicarFlags; o 2º comando é 409 flag.em-aplicacao")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Desliga(bool publicador)
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, publicador ? c.Base.Publicador : c.Negocio);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Desligar(c), sessao, new { motivo = Motivo });

            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
            (await JsonAsync(r))["codigoFatia"]!.GetValue<string>().Should().Be("B2");
            var (flag, lib, acoes) = await EstadoAsync(c);
            (flag.Ligado, flag.Estado).Should().Be((false, EstadoDoFlag.Aplicando));
            lib.Estado.Should().Be(EstadoLiberacao.Aguardando);
            var acao = acoes.Should().ContainSingle().Subject;
            (acao.ProjetoId, acao.FluxoId, acao.Comentario, acao.Estado).Should().Be((c.Base.Pipeline.Projeto.Id, (long?)c.Base.Pipeline.Fluxo.Id, "B2", EstadoAcaoBot.Pedida));

            var outra = await EnviarAsync(_ligada, HttpMethod.Post, Reaplicar(c), sessao, null);
            outra.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(outra)).Should().Be("flag.em-aplicacao");
        }

        [Fact, DisplayName("14: Fatia que não está ligada (aguardando, nunca liberada): 409 flag.nao-esta-ligada")]
        public async Task NaoLigada()
        {
            var c = await CenaAsync(liberada: false);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Desligar(c), await SessaoAsync(_ligada, c.Negocio), new { motivo = Motivo });

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(r)).Should().Be("flag.nao-esta-ligada");
        }

        [Fact, DisplayName("16: Reaplicar grava a Ação AplicarFlags, deixa Ligado como está e põe o flag em aplicando; Fatia segue liberada")]
        public async Task Reaplica()
        {
            var c = await CenaAsync(estadoDoFlag: EstadoDoFlag.Falhou);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Reaplicar(c), await SessaoAsync(_ligada, c.Negocio), null);

            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var (flag, lib, acoes) = await EstadoAsync(c);
            (flag.Ligado, flag.Estado, lib.Estado).Should().Be((true, EstadoDoFlag.Aplicando, EstadoLiberacao.Liberada));
            acoes.Should().ContainSingle().Which.Comentario.Should().Be("B2");
        }

        [Fact, DisplayName("14 e 16: Desligar e Reaplicar simultâneos sobre o mesmo flag: um aceita, o outro recebe 409 (nunca 500)")]
        public async Task ComandosSimultaneos()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Negocio);

            var resposta = await Task.WhenAll(
                EnviarAsync(_ligada, HttpMethod.Post, Desligar(c), sessao, new { motivo = Motivo }),
                EnviarAsync(_ligada, HttpMethod.Post, Reaplicar(c), sessao, null));

            resposta.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Accepted, HttpStatusCode.Conflict]);
            (await EstadoAsync(c)).Acoes.Should().ContainSingle();
        }

        [Fact, DisplayName("20: quem abriu o Fluxo (Aprovador de negócio) não libera: 403 aprovacao.quem-abriu-nao-decide; o MOR libera com motivo e a Fatia fica marcada como autoaprovação")]
        public async Task Autoaprovacao()
        {
            var c = await CenaAsync(liberada: false);
            var abriu = c.Base.Pipeline.Pessoa.Sub;
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(PapelAplicacaoEntity.Criar(c.Base.Id, abriu, PapelAplicacao.AprovadorNegocio));
                ctx.Add(NotaDeEntregaEntity.Criar(c.Base.Pipeline.Fluxo.Id, "B2", "Titulo", "Texto", Agora).Value);
                await ctx.SaveChangesAsync(Ct);
            }
            var url = $"/api/v1/entregas/{c.Base.Pipeline.Entrega.PublicId}/liberacao";

            var recusada = await EnviarAsync(_ligada, HttpMethod.Post, url, await SessaoAsync(_ligada, abriu), new { fatias = new[] { "B2" }, motivo = "Sou o unico responsavel hoje" });
            var semMotivo = await EnviarAsync(_ligada, HttpMethod.Post, url, await SessaoAsync(_ligada, abriu, "mor"), new { fatias = new[] { "B2" } });
            var mor = await EnviarAsync(_ligada, HttpMethod.Post, url, await SessaoAsync(_ligada, abriu, "mor"), new { fatias = new[] { "B2" }, motivo = "Sou o unico responsavel hoje" });

            recusada.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodigoAsync(recusada)).Should().Be("aprovacao.quem-abriu-nao-decide");
            semMotivo.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await CodigoAsync(semMotivo)).Should().Be("liberacao.motivo-invalido");
            mor.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var lib = (await EstadoAsync(c)).Liberacao;
            (lib.Estado, lib.Autoaprovacao, lib.MotivoAutoaprovacao).Should().Be((EstadoLiberacao.Liberando, true, "Sou o unico responsavel hoje"));
        }
    }
}
