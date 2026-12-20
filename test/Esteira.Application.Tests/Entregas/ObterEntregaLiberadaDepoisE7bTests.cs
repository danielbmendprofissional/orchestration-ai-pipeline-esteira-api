using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E7b.1 (spec 12, critério 5): Liberar depois (concluindo ou falhando) não muda o estado da Entrega de origem: Selecionadas ignora LiberadaDepois=true.
    [Trait("Fatia", "E7b")]
    public class ObterEntregaLiberadaDepoisE7bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10, EntregaId = 20;

        private sealed class Opcoes : IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E3Ligada => true;
            public bool E4Ligada => true;
            public bool E7Ligada => true;
        }

        private static T Id<T>(T e, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        private async Task<string> EstadoComLiberacoes(params LiberacaoDaFatiaEntity[] fatias)
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B9", true)])], T0).Value, EntregaId);
            var fluxo = Id(entrega.Fluxos[0], 30);
            foreach (var e in fluxo.Etapas) Id(e, 300 + (long)e.Etapa);
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            fluxo.AplicarAprovacao(T0);
            fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(Id(PessoaEntity.Criar("sub-x", "X", "x@x.com", T0), 99), 3, true, null, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(500, T0.AddMinutes(2));
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(3));
            entrega.RegistrarDecisaoDeLiberacao("sub-n", T0.AddMinutes(10)).IsSuccess.Should().BeTrue();

            var query = Substitute.For<IEntregaQuery>();
            query.ObterAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(ProjetoId, Guid.NewGuid(), "api", "g/api")],
                Liberacao: new LiberacaoDaLeitura(fatias, [], [])));
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.AprovadorNegocio]));
            var gitlab = Substitute.For<IUrlDoGitLab>();
            gitlab.Base.Returns("https://gitlab.exemplo.com/");
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns("sub-leitor");
            var pessoas = Substitute.For<IPessoaRepositorio>();
            var opcoes = new Opcoes();

            var r = await new ObterEntregaHandler(query, autorizacao, gitlab, pessoas, usuario, opcoes, opcoes).Handle(new ObterEntregaQuery(entrega.PublicId), Ct);
            r.IsSuccess.Should().BeTrue();
            return r.Value.Estado;
        }

        private static LiberacaoDaFatiaEntity Decidida(string codigo, bool liberada)
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, codigo, false, T0);
            l.Decidir("sub-n", "Negocio", T0.AddMinutes(10)).IsSuccess.Should().BeTrue();
            if (liberada) l.MarcarLiberada(T0.AddMinutes(11));
            return l;
        }

        private static LiberacaoDaFatiaEntity Depois(string codigo, bool falha)
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, codigo, false, T0);
            l.LiberarDepois("sub-n", "Negocio", T0.AddDays(2)).IsSuccess.Should().BeTrue();
            if (falha) l.MarcarFalhaAoLiberar(); else l.MarcarLiberada(T0.AddDays(2));
            return l;
        }

        [Fact, DisplayName("5: Fatia liberada depois que falha não leva a Entrega a bloqueada-ou-falha")]
        public async Task FalhaDepoisNaoAfetaAEntrega()
            => (await EstadoComLiberacoes(Decidida("B2", true), Depois("B9", falha: true))).Should().Be("concluida");

        [Fact, DisplayName("5: Fatia liberando depois não deixa a Entrega concluída em andamento")]
        public async Task LiberandoDepoisNaoAfetaAEntrega()
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B9", false, T0);
            l.LiberarDepois("sub-n", "Negocio", T0.AddDays(2)).IsSuccess.Should().BeTrue();

            (await EstadoComLiberacoes(Decidida("B2", true), l)).Should().Be("concluida");
        }

        [Fact, DisplayName("5: Fatia liberada depois e concluída também é ignorada")]
        public async Task LiberadaDepoisIgnorada()
            => (await EstadoComLiberacoes(Decidida("B2", true), Depois("B9", falha: false))).Should().Be("concluida");
    }
}
