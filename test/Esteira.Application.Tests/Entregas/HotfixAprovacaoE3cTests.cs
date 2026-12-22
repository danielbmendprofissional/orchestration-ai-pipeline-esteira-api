using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E3c.6 (spec 16, critério 20): quem pediu o hotfix não aprova o QA nem o HML (rota e permissões); o MOR aprova com motivo.
    [Trait("Fatia", "E3c")]
    public class HotfixAprovacaoE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
        private readonly PessoaEntity _abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
        private readonly PessoaEntity _pediu = Id(PessoaEntity.Criar("sub-pediu", "Quem Pediu", "p@x.com", T0), 4);
        private readonly EntregaEntity _entrega;

        public HotfixAprovacaoE3cTests()
        {
            var pedido = Id(PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 42, "Login quebrado", ExecutorDoHotfix.Agente, _pediu, T0).Value, 55);
            _entrega = Id(EntregaEntity.AbrirHotfix(_aplicacao, _abriu, _projeto, true, pedido, T0).Value, 20);
            var qa = Id(_entrega.Fluxos[0], 30).Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(1, T0.AddMinutes(1));
            qa.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
        }

        private (DecidirEtapaHandler Handler, IUnitOfWork Uow) Handler(bool ehMor)
        {
            var entregas = Substitute.For<IEntregaRepositorio>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            var pessoas = Substitute.For<IPessoaRepositorio>();
            var pedidos = Substitute.For<IPedidoDeHotfixRepositorio>();
            var uow = Substitute.For<IUnitOfWork>();
            var usuario = Substitute.For<IUsuarioAtual>();
            entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            acesso.ObterPublicIdAsync(7, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            usuario.Id.Returns(_pediu.Sub);
            usuario.EhMor.Returns(ehMor);
            pessoas.ObterPorSubAsync(_pediu.Sub, Arg.Any<CancellationToken>()).Returns(_pediu);
            autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(ehMor, [PapelAplicacao.AprovadorTecnico]));
            pedidos.ObterQuemPediuAsync(55, Arg.Any<CancellationToken>()).Returns((long?)_pediu.Id);

            return (new DecidirEtapaHandler(entregas, autorizacao, acesso, pessoas, uow, Substitute.For<IAuditoria>(), usuario,
                new RelogioFixo(T0.AddHours(1)), Substitute.For<IPublicadorDeEventos>(), pedidos: pedidos), uow);
        }

        [Fact, DisplayName("20: quem pediu o hotfix (não MOR) tenta aprovar o QA: 403 e nada é gravado")]
        public async Task QuemPediuNaoAprovaARota()
        {
            var (h, uow) = Handler(ehMor: false);

            var r = await h.Handle(new AprovarEtapaCommand(_entrega.PublicId, _entrega.Fluxos[0].PublicId, "qa", null), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("hotfix.quem-pediu-nao-aprova");
            r.Errors.Single().Type.Should().Be(TipoErro.Forbidden);
            await uow.DidNotReceive().SaveChangesAsync();
            _entrega.Fluxos[0].Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Fact, DisplayName("20: MOR que pediu aprova o QA como autoaprovação, com motivo")]
        public async Task MorQuePediuAutoaprova()
        {
            var (h, uow) = Handler(ehMor: true);

            var sem = await h.Handle(new AprovarEtapaCommand(_entrega.PublicId, _entrega.Fluxos[0].PublicId, "qa", null), Ct);
            sem.Errors.Single().Code.Should().Be("aprovacao.corpo-invalido");

            var r = await h.Handle(new AprovarEtapaCommand(_entrega.PublicId, _entrega.Fluxos[0].PublicId, "qa", "aprovado pelo MOR que pediu"), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Autoaprovacao.Should().BeTrue();
            await uow.Received(1).SaveChangesAsync();
        }

        [Fact, DisplayName("20: permissões do Fluxo: quem pediu (Aprovador) não tem podeAprovar, mas reprova; MOR que pediu aprova como autoaprovação")]
        public void PermissoesDoFluxoDeQuemPediu()
        {
            var fluxo = _entrega.Fluxos[0];

            var t = PermissoesDoFluxo.Calcular(fluxo, new AcessoAplicacao(false, [PapelAplicacao.AprovadorTecnico]), leitorAbriu: false, e3Ligada: true, leitorPediu: true);
            (t.PodeAprovar, t.PodeReprovar, t.SeraAutoaprovacao).Should().Be((false, true, false));

            var mor = PermissoesDoFluxo.Calcular(fluxo, new AcessoAplicacao(true, []), leitorAbriu: false, e3Ligada: true, leitorPediu: true);
            (mor.PodeAprovar, mor.SeraAutoaprovacao).Should().Be((true, true));
        }

        [Fact, DisplayName("20: leitura da Entrega de hotfix traz permissoes sem podeAprovar para quem pediu")]
        public async Task LeituraDeQuemPediu()
        {
            var query = Substitute.For<IEntregaQuery>();
            query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(
                new EntregaParaLeitura(_entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(10, Guid.NewGuid(), "api", "g/api")],
                    PedidoDeHotfixPorPessoaId: _pediu.Id));
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.AprovadorTecnico]));
            var pessoas = Substitute.For<IPessoaRepositorio>();
            pessoas.ObterPorSubAsync(_pediu.Sub, Arg.Any<CancellationToken>()).Returns(_pediu);
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns(_pediu.Sub);
            var opcoes = Substitute.For<IOpcoesDeAprovacao>();
            opcoes.E3Ligada.Returns(true);

            var r = await new ObterEntregaHandler(query, autorizacao, Substitute.For<IUrlDoGitLab>(), pessoas, usuario, opcoes)
                .Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            var p = r.Value.Fluxos.Single().Permissoes;
            (p.PodeAprovar, p.PodeReprovar).Should().Be((false, true));
        }
    }
}
