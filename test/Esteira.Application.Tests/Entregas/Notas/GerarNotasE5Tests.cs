using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E5.2 (critérios 3 e 4): POST notas/gerar. Membro, Aprovador técnico ou MOR; só depois de o hml começar.
    [Trait("Fatia", "E5")]
    public class GerarNotasE5Tests
    {
        private const long AppId = 7, FluxoIdBanco = 30;
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IGeradorDeNotas _gerador = Substitute.For<IGeradorDeNotas>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public GerarNotasE5Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], FluxoIdBanco);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);

            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _gerador.GerarAsync(AppId, _fluxo, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            Entrar(false, PapelAplicacao.Membro);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private void HmlComecou() => _fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();

        private Task<Result> Chamar(Guid? fluxoId = null)
            => new GerarNotasHandler(_entregas, _autorizacao, _gerador).Handle(new GerarNotasCommand(_entrega.PublicId, fluxoId ?? _fluxo.PublicId), Ct);

        [Fact, DisplayName("4: antes de o Fluxo começar recusa 409 notas.fluxo-nao-comecou e não gera")]
        public async Task SemHml()
        {
            var r = await Chamar();

            r.IsSuccess.Should().BeFalse();
            r.Errors.Should().ContainSingle().Which.Should().Match<Erro>(e => e.Code == "notas.fluxo-nao-comecou" && e.Type == TipoErro.Conflict);
            await _gerador.DidNotReceiveWithAnyArgs().GerarAsync(default, default!, default);
        }

        [Fact, DisplayName("3: Membro aciona Gerar com o hml em andamento: o gerador roda com a Aplicação e o Fluxo")]
        public async Task Gera()
        {
            HmlComecou();

            var r = await Chamar();

            r.IsSuccess.Should().BeTrue();
            await _gerador.Received(1).GerarAsync(AppId, _fluxo, Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("3: Aprovador técnico e MOR também geram")]
        [InlineData(PapelAplicacao.AprovadorTecnico, false)]
        [InlineData(PapelAplicacao.Publicador, true)]
        public async Task OutrosQueGeram(PapelAplicacao papel, bool mor)
        {
            HmlComecou();
            Entrar(mor, papel);

            (await Chamar()).IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("Papel sem EditarNotas (Publicador, Analista) recebe 403 acesso.papel-insuficiente")]
        [InlineData(PapelAplicacao.Publicador)]
        [InlineData(PapelAplicacao.Analista)]
        public async Task SemPermissao(PapelAplicacao papel)
        {
            HmlComecou();
            Entrar(false, papel);

            var r = await Chamar();

            r.Errors.Should().ContainSingle().Which.Should().Match<Erro>(e => e.Code == "acesso.papel-insuficiente" && e.Type == TipoErro.Forbidden);
            await _gerador.DidNotReceiveWithAnyArgs().GerarAsync(default, default!, default);
        }

        [Fact, DisplayName("Sem papel nenhum ou Fluxo inexistente: 404 entrega.nao-encontrada, igual nos dois")]
        public async Task NaoEncontrada()
        {
            Entrar(false);
            var semPapel = await Chamar();
            Entrar(false, PapelAplicacao.Membro);
            var semFluxo = await Chamar(Guid.NewGuid());

            foreach (var r in new[] { semPapel, semFluxo })
                r.Errors.Should().ContainSingle().Which.Code.Should().Be("entrega.nao-encontrada");
        }

        [Fact, DisplayName("Fluxo Superado recusa a escrita com 409 notas.fluxo-superado")]
        public async Task Superado()
        {
            HmlComecou();
            _fluxo.Superar(99, T0).IsSuccess.Should().BeTrue();

            var r = await Chamar();

            r.Errors.Should().ContainSingle().Which.Should().Match<Erro>(e => e.Code == "notas.fluxo-superado" && e.Type == TipoErro.Conflict);
        }

        [Fact, DisplayName("2: GitLab fora: o erro do gerador (503 notas.leitura-indisponivel) chega ao chamador")]
        public async Task GitLabFora()
        {
            HmlComecou();
            _gerador.GerarAsync(AppId, _fluxo, Arg.Any<CancellationToken>()).Returns(Result.Falha(NotasErros.LeituraIndisponivel));

            var r = await Chamar();

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("notas.leitura-indisponivel");
        }
    }
}
