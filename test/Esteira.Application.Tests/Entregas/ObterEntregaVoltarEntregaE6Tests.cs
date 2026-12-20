using System.ComponentModel;
using System.Reflection;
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
    // E6: `podeVoltarEntrega` usa o mesmo predicado de VoltarEntregaAsync: só o Fluxo com prd `concluida` conta como publicado (prd que falhou não).
    [Trait("Fatia", "E6")]
    public class ObterEntregaVoltarEntregaE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;

        private sealed class OpcoesFalsas : IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E3Ligada => true;
            public bool E4Ligada => true;
            public bool E6Ligada => true;
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static async Task<bool?> PodeVoltar(string statusDoSegundo)
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), 10);
            var front = Id(ProjetoEntity.Criar(AppId, 102, "g/front", "front", Stack.Angular), 11);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
            [
                new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(front, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])
            ], T0).Value, 20);
            var n = 0;
            foreach (var (f, status) in entrega.Fluxos.Zip(new[] { "success", statusDoSegundo }))
            {
                Id(f, 30 + n);
                foreach (var e in f.Etapas) Id(e, 300 + 10 * n + (long)e.Etapa);
                f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(500 + n, T0);
                f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline(status, T0.AddMinutes(1));
                n++;
            }

            var query = Substitute.For<IEntregaQuery>();
            query.ObterAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                entrega, Guid.NewGuid(), "App", "Quem Abriu",
                [new ProjetoDoFluxo(10, Guid.NewGuid(), "api", "g/api"), new ProjetoDoFluxo(11, Guid.NewGuid(), "front", "g/front")],
                Rollbacks: [], FluxosDosProjetos: [.. entrega.Fluxos]));
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            var gitlab = Substitute.For<IUrlDoGitLab>();
            gitlab.Base.Returns("https://gitlab.exemplo.com/");
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns("sub-leitor");
            var pessoas = Substitute.For<IPessoaRepositorio>();
            pessoas.ObterPorSubAsync("sub-leitor", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-leitor", "Leitor", "l@x.com", T0), 4));
            var opcoes = new OpcoesFalsas();

            var r = await new ObterEntregaHandler(query, autorizacao, gitlab, pessoas, usuario, opcoes, opcoes).Handle(new ObterEntregaQuery(entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            return r.Value.Fluxos.First().Permissoes.PodeVoltarEntrega;
        }

        [Fact, DisplayName("E6: dois Fluxos com prd concluida: podeVoltarEntrega")]
        public async Task DoisConcluidos() => (await PodeVoltar("success")).Should().BeTrue();

        [Fact, DisplayName("E6: um concluido e um com prd que falhou conta só um publicado: sem podeVoltarEntrega")]
        public async Task UmConcluidoUmFalhou() => (await PodeVoltar("failed")).Should().BeFalse();
    }
}
