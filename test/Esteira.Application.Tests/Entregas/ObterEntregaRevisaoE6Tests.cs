using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6 review: a leitura da Entrega expõe `alvoDoRollback` por Fluxo, calcula `podeReverter` com as mesmas recusas da rota (sem alvo, `contract`,
    // Projeto da Esteira, Fluxo que não é o mais recente) e traz `podeDesvincular`/`podeCancelarEntrega` em `permissoes`.
    [Trait("Fatia", "E6")]
    public class ObterEntregaRevisaoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ApiId = 10, WebId = 11;

        private sealed class OpcoesFalsas(bool e6) : IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E3Ligada => true;
            public bool E4Ligada => true;
            public bool E6Ligada { get; } = e6;
        }

        private readonly IEntregaQuery _query = Substitute.For<IEntregaQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
        private readonly PessoaEntity _abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
        private readonly ProjetoEntity _api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ApiId);
        private readonly ProjetoEntity _web = Id(ProjetoEntity.Criar(AppId, 102, "g/web", "web", Stack.Angular), WebId);

        public ObterEntregaRevisaoE6Tests()
        {
            _usuario.Id.Returns("sub-leitor");
            _pessoas.ObterPorSubAsync("sub-leitor", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-leitor", "Leitor", "l@x.com", T0), 4));
            Acesso(false, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Acesso(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private static void Producao(FluxoEntity f, string sha, string? versao = null)
        {
            f.RegistrarSha(sha);
            f.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            f.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            f.AplicarAprovacao(T0);
            var quem = Id(PessoaEntity.Criar("sub-x", "X", "x@x.com", T0), 99);
            f.Etapa(EtapaDoFluxo.Prd).Confirmar(quem, 3, true, null, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(500, T0.AddMinutes(2));
            f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(3));
            if (versao is not null)
                f.AtribuirVersao(VersaoPublicada.Criar(versao).Value).IsSuccess.Should().BeTrue();
        }

        // Entrega de um Fluxo do Projeto, com ids (Entrega e Fluxo) dados; `publicado` leva a prd a concluida.
        private (EntregaEntity Entrega, FluxoEntity Fluxo) Entrega(ProjetoEntity projeto, long fluxoId, char sha, bool contract = false, string? versao = null, bool publicado = true)
        {
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true, contract)])], T0).Value, 1000 + fluxoId);
            var fluxo = Id(entrega.Fluxos[0], fluxoId);
            foreach (var e in fluxo.Etapas) Id(e, fluxoId * 10 + (long)e.Etapa);
            if (publicado)
                Producao(fluxo, new string(sha, 40), versao);
            return (entrega, fluxo);
        }

        private async Task<EntregaDto> Ler(
            EntregaEntity entrega, IReadOnlyList<FluxoEntity>? doProjeto = null, IReadOnlyList<(long, long)>? dependencias = null,
            bool daEsteira = false, bool e6 = true)
        {
            var projetos = entrega.Fluxos.Select(f => f.ProjetoId).Distinct()
                .Select(id => new ProjetoDoFluxo(id, Guid.NewGuid(), id == ApiId ? "api" : "web", "g/x", daEsteira && id == ApiId)).ToList();
            _query.ObterAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                entrega, Guid.NewGuid(), "App", "Quem Abriu", projetos, Rollbacks: [], FluxosDosProjetos: doProjeto, Dependencias: dependencias));
            var opcoes = new OpcoesFalsas(e6);
            var handler = new ObterEntregaHandler(_query, _autorizacao, Substitute.For<IUrlDoGitLab>(), _pessoas, _usuario, opcoes, opcoes);

            var r = await handler.Handle(new ObterEntregaQuery(entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            return r.Value;
        }

        [Fact, DisplayName("5: `alvoDoRollback` do Fluxo publicado traz sha e versão do Fluxo anterior; sem anterior fica nulo")]
        public async Task AlvoDoRollback()
        {
            var anterior = Entrega(_api, 29, 'a', versao: "1.2.0").Fluxo;
            var (entrega, atual) = Entrega(_api, 30, 'b');

            var f = (await Ler(entrega, [anterior, atual])).Fluxos.Single();
            var sem = (await Ler(entrega, [atual])).Fluxos.Single();

            f.AlvoDoRollback.Should().Be(new AlvoDoRollbackDto(new string('a', 40), "1.2.0"));
            sem.AlvoDoRollback.Should().BeNull();
        }

        [Fact, DisplayName("5: sem Features:E6 `alvoDoRollback` não sai no JSON")]
        public async Task SemE6()
        {
            var anterior = Entrega(_api, 29, 'a').Fluxo;
            var (entrega, atual) = Entrega(_api, 30, 'b');

            var json = JsonSerializer.Serialize(await Ler(entrega, [anterior, atual], e6: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));

            foreach (var campo in new[] { "alvoDoRollback", "podeDesvincular", "podeCancelarEntrega" })
                json.Should().NotContain($"\"{campo}\"");
        }

        [Fact, DisplayName("6: com alvo o Publicador pode reverter; sem Fluxo anterior publicado, não (rollback.sem-versao-anterior)")]
        public async Task SemVersaoAnterior()
        {
            var anterior = Entrega(_api, 29, 'a').Fluxo;
            var (entrega, atual) = Entrega(_api, 30, 'b');

            var com = (await Ler(entrega, [anterior, atual])).Fluxos.Single().Permissoes;
            var sem = (await Ler(entrega, [atual])).Fluxos.Single().Permissoes;

            com.PodeReverter.Should().BeTrue();
            sem.PodeReverter.Should().BeFalse();
            sem.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.sem-versao-anterior");
        }

        [Fact, DisplayName("6: `contract` aplicado esconde o botão do Publicador (rollback.contract-aplicado) e o mostra para o MOR")]
        public async Task Contract()
        {
            var anterior = Entrega(_api, 29, 'a').Fluxo;
            var (entrega, atual) = Entrega(_api, 30, 'b', contract: true);

            var publicador = (await Ler(entrega, [anterior, atual])).Fluxos.Single().Permissoes;
            Acesso(true, PapelAplicacao.Publicador);
            var mor = (await Ler(entrega, [anterior, atual])).Fluxos.Single().Permissoes;

            publicador.PodeReverter.Should().BeFalse();
            publicador.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.contract-aplicado");
            mor.PodeReverter.Should().BeTrue();
        }

        [Fact, DisplayName("6: Projeto da própria Esteira não tem rollback (rollback.projeto-da-esteira)")]
        public async Task ProjetoDaEsteira()
        {
            var anterior = Entrega(_api, 29, 'a').Fluxo;
            var (entrega, atual) = Entrega(_api, 30, 'b');

            var p = (await Ler(entrega, [anterior, atual], daEsteira: true)).Fluxos.Single().Permissoes;

            p.PodeReverter.Should().BeFalse();
            p.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.projeto-da-esteira");
        }

        [Fact, DisplayName("6: Projeto da Esteira com Fluxo que não é o mais recente sai rollback.projeto-da-esteira, não fluxo-invalido")]
        public async Task ProjetoDaEsteiraNaoMaisRecente()
        {
            var a = Entrega(_api, 28, 'a').Fluxo;
            var (entrega, meio) = Entrega(_api, 29, 'b');
            var recente = Entrega(_api, 30, 'c').Fluxo;

            var p = (await Ler(entrega, [a, meio, recente], daEsteira: true)).Fluxos.Single().Permissoes;

            p.PodeReverter.Should().BeFalse();
            p.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.projeto-da-esteira");
        }

        [Fact, DisplayName("6 (review): Fluxo C no qa com B executando a prd: `podeReverter` false com rollback.fluxo-invalido, não producao-ocupada")]
        public async Task FluxoForaDeProducaoComOutroPublicandoDiz_FluxoInvalido()
        {
            var anterior = Entrega(_api, 29, 'a').Fluxo;
            var (entrega, c) = Entrega(_api, 32, 'c', publicado: false);
            var b = Entrega(_api, 31, 'b', publicado: false).Fluxo;
            b.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9, T0.AddHours(1));

            var p = (await Ler(entrega, [anterior, c, b])).Fluxos.Single().Permissoes;

            p.PodeReverter.Should().BeFalse();
            p.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.fluxo-invalido");
        }

        [Fact, DisplayName("6: outro Fluxo do Projeto com a prd executando: `podeReverter` false com rollback.producao-ocupada")]
        public async Task OutroPublicandoBloqueiaReverter()
        {
            var anterior = Entrega(_api, 29, 'a').Fluxo;
            var (entrega, atual) = Entrega(_api, 30, 'b');
            var outro = Entrega(_api, 31, 'c', publicado: false).Fluxo;
            outro.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9, T0.AddHours(1));

            var p = (await Ler(entrega, [anterior, atual, outro])).Fluxos.Single().Permissoes;

            p.PodeReverter.Should().BeFalse();
            p.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.producao-ocupada");
        }

        [Fact, DisplayName("6: outro Fluxo do Projeto aguardando aprovação não confirmada não bloqueia `podeReverter`")]
        public async Task OutroAguardandoNaoBloqueiaReverter()
        {
            var anterior = Entrega(_api, 29, 'a').Fluxo;
            var (entrega, atual) = Entrega(_api, 30, 'b');
            var outro = Entrega(_api, 31, 'c', publicado: false).Fluxo;
            outro.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            outro.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            outro.AplicarAprovacao(T0);
            outro.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);

            var p = (await Ler(entrega, [anterior, atual, outro])).Fluxos.Single().Permissoes;

            p.PodeReverter.Should().BeTrue();
        }

        [Fact, DisplayName("3 (review): Fluxo que não é o mais recente do Projeto não pode reverter (rollback.fluxo-invalido)")]
        public async Task NaoEOMaisRecente()
        {
            var a = Entrega(_api, 28, 'a').Fluxo;
            var (entrega, meio) = Entrega(_api, 29, 'b');
            var recente = Entrega(_api, 30, 'c').Fluxo;

            var p = (await Ler(entrega, [a, meio, recente])).Fluxos.Single().Permissoes;

            p.PodeReverter.Should().BeFalse();
            p.MotivoDeNaoPoder.Should().ContainKey("reverter").WhoseValue.Should().Be("rollback.fluxo-invalido");
        }

        private (EntregaEntity Entrega, FluxoEntity Api, FluxoEntity Web) ApiEWeb()
        {
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _abriu,
            [
                new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(_web, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])
            ], T0).Value, 2000);
            var api = Id(entrega.Fluxos[0], 40);
            var web = Id(entrega.Fluxos[1], 41);
            foreach (var f in entrega.Fluxos)
                foreach (var e in f.Etapas) Id(e, f.Id * 10 + (long)e.Etapa);
            return (entrega, api, web);
        }

        [Fact, DisplayName("7: `podeDesvincular` é false no Fluxo de que o outro Fluxo vivo depende (cancelamento.dependente) e true no que ninguém depende")]
        public async Task PodeDesvincular()
        {
            var (entrega, api, web) = ApiEWeb();

            var dto = await Ler(entrega, dependencias: [(WebId, ApiId)]);

            var daApi = dto.Fluxos.Single(f => f.Id == api.PublicId).Permissoes;
            var daWeb = dto.Fluxos.Single(f => f.Id == web.PublicId).Permissoes;
            daApi.PodeDesvincular.Should().BeFalse();
            daApi.MotivoDeNaoPoder.Should().ContainKey("desvincular").WhoseValue.Should().Be("cancelamento.dependente");
            daWeb.PodeDesvincular.Should().BeTrue();
        }

        [Fact, DisplayName("7: `podeDesvincular` continua true quando o outro Fluxo vivo já foi publicado (só a dependência recusa)")]
        public async Task PodeDesvincularOutroJaPublicado()
        {
            var (entrega, api, web) = ApiEWeb();
            web.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0);
            web.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1));

            var dto = await Ler(entrega, dependencias: []);

            var daApi = dto.Fluxos.Single(f => f.Id == api.PublicId).Permissoes;
            daApi.PodeDesvincular.Should().BeTrue();
            daApi.MotivoDeNaoPoder.Should().NotContainKey("desvincular");
        }

        [Fact, DisplayName("7: `podeCancelarEntrega` só com todo Fluxo vivo cancelável e o papel; senão diz o motivo")]
        public async Task PodeCancelarEntrega()
        {
            var (entrega, api, web) = ApiEWeb();

            var todos = (await Ler(entrega)).Fluxos[0].Permissoes;
            Producao(web, new string('w', 40));
            var umPublicado = (await Ler(entrega)).Fluxos[0].Permissoes;
            Acesso(false, PapelAplicacao.Membro);
            var semPapel = (await Ler(entrega)).Fluxos[0].Permissoes;

            todos.PodeCancelarEntrega.Should().BeTrue();
            umPublicado.PodeCancelarEntrega.Should().BeFalse();
            umPublicado.MotivoDeNaoPoder.Should().ContainKey("cancelarEntrega").WhoseValue.Should().Be("cancelamento.fluxo-invalido");
            semPapel.PodeCancelarEntrega.Should().BeFalse();
            semPapel.MotivoDeNaoPoder.Should().ContainKey("cancelarEntrega").WhoseValue.Should().Be("acesso.papel-insuficiente");
        }

        [Fact, DisplayName("E6 review: Projeto da própria Esteira não tem `alvoDoRollback` (mesma recusa de podeReverter)")]
        [Trait("Fatia", "E6")]
        public async Task SemAlvoNoProjetoDaEsteira()
        {
            var anterior = Entrega(_api, 29, 'a', versao: "1.2.0").Fluxo;
            var (entrega, atual) = Entrega(_api, 30, 'b');

            var f = (await Ler(entrega, [anterior, atual], daEsteira: true)).Fluxos.Single();

            f.AlvoDoRollback.Should().BeNull();
        }
    }
}
