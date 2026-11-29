using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Data.Analises;
using Esteira.Data.Entregas;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Pipeline;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Excecoes
{
    // Apoio dos testes HTTP da E2b.3: sessão falsa, chamadas e cenários (Aplicação, papéis, Achados, Exceções).
    internal sealed class ExcecoesHttp(InfraestruturaFixture infra)
    {
        public static CancellationToken Ct => TestContext.Current.CancellationToken;
        public static readonly DateTime Agora = DateTime.UtcNow;
        public const string Motivo = "Motivo **da pessoa** <b>com marcação</b> e mais de vinte caracteres";
        public const string Titulo = "<script>alert('x')</script> injeção";

        public WebApplicationFactory<Program> Ligada = default!, Desligada = default!;

        public void Preparar(ApiDeTeste api)
        {
            Ligada = api.WithWebHostBuilder(b => { b.UseSetting("Features:E2b", "true"); b.UseSetting("Features:E2", "true"); });
            Desligada = api.WithWebHostBuilder(b => { b.UseSetting("Features:E2b", ""); b.UseSetting("Features:E2", "true"); });
        }

        public static async Task<string> SessaoAsync(WebApplicationFactory<Program> api, string sub, params string[] perfis)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", sub, perfis);
            var id = Guid.NewGuid().ToString("N");
            await api.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            return id;
        }

        public static Task<HttpResponseMessage> EnviarAsync(
            WebApplicationFactory<Program> api, HttpMethod metodo, string url, string? sessao, object? corpo = null, int? pagina = null, int? tamanho = null)
        {
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(metodo, url);
            if (sessao is not null)
                pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            if (pagina is not null)
                pedido.Headers.Add("X-Page", pagina.ToString());
            if (tamanho is not null)
                pedido.Headers.Add("X-Page-Size", tamanho.ToString());
            if (corpo is not null)
                pedido.Content = new StringContent(JsonSerializer.Serialize(corpo), Encoding.UTF8, "application/json");
            return cliente.SendAsync(pedido, Ct);
        }

        public static async Task<JsonNode> JsonAsync(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync(Ct))!;

        public static async Task<string> CodigoAsync(HttpResponseMessage r) => (await JsonAsync(r))["errors"]![0]!["code"]!.GetValue<string>();

        public static object Pedido(Guid aplicacao, string chave, string[]? ambientes = null, int dias = 30, string? tipo = null, string? motivo = null, Guid? renovaId = null)
            => new
            {
                aplicacaoId = aplicacao,
                achado = new { chaveDoTipo = chave, titulo = "ignorado", fonte = "ignorada", severidade = "baixa" },
                tipo = tipo ?? "risco-aceito",
                ambientes = ambientes ?? ["qa"],
                validaAte = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(dias).ToString("yyyy-MM-dd"),
                motivo = motivo ?? Motivo,
                renovaId
            };

        // Aplicação com Projeto e Entrega (CenarioDePipeline), Análise de deploy no qa com os Achados e uma pessoa por papel.
        public sealed class Cenario
        {
            public CenarioDePipeline Pipeline = default!;
            public Guid AplicacaoId => Pipeline.Aplicacao.PublicId;
            public long Id => Pipeline.Aplicacao.Id;
            public string Membro = default!, Aprovador = default!, Publicador = default!, Outro = default!;
        }

        public async Task<Cenario> CriarAsync(params (SeveridadeAchado Sev, string Regra)[] achados)
        {
            var c = new Cenario { Pipeline = await CenarioDePipeline.CriarAsync(infra) };
            string Sub(string p) => $"sub-{p}-{Guid.NewGuid():N}";
            (c.Membro, c.Aprovador, c.Publicador, c.Outro) = (Sub("m"), Sub("a"), Sub("p"), Sub("o"));
            await using var ctx = ContextoDoCadastro.Novo(infra);
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, c.Membro, PapelAplicacao.Membro));
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, c.Aprovador, PapelAplicacao.AprovadorTecnico));
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, c.Publicador, PapelAplicacao.Publicador));
            await ctx.SaveChangesAsync(Ct);
            if (achados.Length > 0)
                await GravarAnaliseAsync(c, 900 + Random.Shared.Next(1000), achados);
            return c;
        }

        public async Task GravarAnaliseAsync(Cenario c, long pipeline, params (SeveridadeAchado Sev, string Regra)[] achados)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var analise = AnaliseEntity.Criar(c.Pipeline.Fluxo.Id, AmbienteDeploy.Qa, EscopoAnalise.Deploy, "k8s-a", "opengrep", TipoAnalise.Ferramenta,
                VereditoAnalise.Reprovado, null, pipeline, Agora.AddMinutes(-10),
                achados.Select(a => new NovoAchado(a.Sev, Titulo, a.Regra, "a.cs", 1, null)).ToList()).Value;
            await new AnaliseRepositorio(ctx).SubstituirAsync(c.Pipeline.Fluxo.Id, AmbienteDeploy.Qa, EscopoAnalise.Deploy, pipeline, [analise], Ct);
            await ctx.SaveChangesAsync(Ct);
        }

        // Etapa qa bloqueada por resultado.bloqueado e a decisão bloqueada gravada (o que o esteira-resultado deixaria).
        public async Task BloquearEtapaQaAsync(Cenario c, long pipeline, params (SeveridadeAchado Sev, string Regra)[] achados)
        {
            await GravarAnaliseAsync(c, pipeline, achados);
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(CenarioDePipeline.Sha);
            var etapa = fluxo.Etapa(EtapaDoFluxo.Qa);
            etapa.IniciarExecucao(pipeline, Agora.AddMinutes(-20));
            etapa.Bloquear("resultado.bloqueado", Agora.AddMinutes(-10));
            await new AnaliseRepositorio(ctx).RegistrarDecisaoAsync(fluxo.Id, AmbienteDeploy.Qa, MomentoDoGate.Resultado,
                new AvaliacaoDoGate(DecisaoGate.Bloqueado, new ContagemDeSeveridade(achados.Count(a => a.Sev == SeveridadeAchado.Critica), achados.Count(a => a.Sev == SeveridadeAchado.Alta), 0, 0),
                    "resultado.bloqueado"), pipeline, Agora.AddMinutes(-10), Ct);
            await ctx.SaveChangesAsync(Ct);
        }

        public async Task<EtapaFluxoEntity> EtapaQaAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await ctx.Set<EtapaFluxoEntity>().AsNoTracking().SingleAsync(e => e.FluxoId == c.Pipeline.Fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct);
        }

        // Exceção gravada direto no banco (sem passar pela rota), no estado pedido.
        public async Task<ExcecaoEntity> SemearAsync(
            Cenario c, string chave, EstadoExcecao estado = EstadoExcecao.Pendente, int diasDeValidade = 30, string pedidaPor = "sub-ana", string titulo = "titulo semeado",
            IReadOnlyList<AmbienteDeploy>? ambientes = null)
        {
            var e = ExcecaoEntity.Pedir(new NovoPedidoDeExcecao(c.Id, chave, titulo, "opengrep", "r", SeveridadeAchado.Alta, TipoExcecao.RiscoAceito,
                ambientes ?? [AmbienteDeploy.Qa], DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30), new string('m', 20), null, null, null),
                new PessoaDaExcecao(pedidaPor, "Ana"), Agora).Value;
            await using var ctx = ContextoDoCadastro.Novo(infra);
            ctx.Add(e);
            await ctx.SaveChangesAsync(Ct);
            var quem = new PessoaDaExcecao("sub-chefe", "Chefe");
            switch (estado)
            {
                case EstadoExcecao.Ativa:
                case EstadoExcecao.Revogada:
                    e.Aprovar(quem, false, null, Agora);
                    if (estado == EstadoExcecao.Revogada)
                    {
                        await ctx.SaveChangesAsync(Ct);
                        e.Revogar(quem, new string('r', 10), Agora);
                    }
                    break;
                case EstadoExcecao.Reprovada: e.Reprovar(quem, new string('r', 10), Agora); break;
                case EstadoExcecao.Cancelada: e.Cancelar(new PessoaDaExcecao(pedidaPor, "Ana"), Agora); break;
            }
            await ctx.SaveChangesAsync(Ct);
            if (diasDeValidade != 30)
            {
                typeof(ExcecaoEntity).GetProperty(nameof(ExcecaoEntity.ValidaAte))!.SetValue(e, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(diasDeValidade));
                await ctx.SaveChangesAsync(Ct);
            }
            return e;
        }
    }
}
