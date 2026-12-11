using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4b.3 (critérios 5 e 6): PUT tipo-da-mudança. Publicador ou MOR; só antes de confirmar a produção e sem número.
    [Trait("Fatia", "E4b")]
    public class AlterarTipoDaMudancaE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10;

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public AlterarTipoDaMudancaE4bTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _usuario.Id.Returns("sub-bia");
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), PessoaId));
            Entrar(false, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private Task<Result> Chamar(string? tipo, Guid? fluxoId = null, Guid? entregaId = null)
            => new AlterarTipoDaMudancaHandler(_entregas, _autorizacao, _pessoas, _uow, _auditoria, _usuario)
                .Handle(new AlterarTipoDaMudancaCommand(entregaId ?? _entrega.PublicId, fluxoId ?? _fluxo.PublicId, tipo), Ct);

        private void Confirmar()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            _fluxo.AplicarAprovacao(T0);
            var quem = Id(PessoaEntity.Criar("sub-x", "X", "x@x.com", T0), 99);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(quem, 3, true, null, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("5: Publicador troca minor por major: grava, audita antes/depois com o nome e commita")]
        public async Task PublicadorAltera()
        {
            var r = await Chamar("major");

            r.IsSuccess.Should().BeTrue();
            _fluxo.TipoMudanca.Should().Be(TipoMudanca.Major);
            _auditoria.Received(1).Registrar("Fluxo", _fluxo.PublicId, AcaoAuditoria.Alterou,
                Arg.Is<object?>(o => o!.ToString()!.Contains("Minor", StringComparison.OrdinalIgnoreCase)),
                Arg.Is<object?>(o => o!.ToString()!.Contains("Major", StringComparison.OrdinalIgnoreCase)),
                Arg.Is<DadosDoRegistro>(d => d.UsuarioNome == "Fulana" && d.AplicacaoId == AppId && d.Categoria == CategoriaAuditoria.Entrega));
            await _uow.Received(1).SaveChangesAsync();
            await _uow.Received(1).CommitAsync();
        }

        [Fact, DisplayName("5: MOR sem papel troca o tipo")]
        public async Task MorAltera()
        {
            Entrar(true);

            (await Chamar("Major")).IsSuccess.Should().BeTrue();
            _fluxo.TipoMudanca.Should().Be(TipoMudanca.Major);
        }

        [Fact, DisplayName("5: mesmo tipo responde sucesso sem gravar nem auditar")]
        public async Task MesmoTipo()
        {
            var r = await Chamar("minor");

            r.IsSuccess.Should().BeTrue();
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("6: já confirmado para produção: 409 fluxo.tipo-travado, nada gravado")]
        public async Task TravadoPorConfirmacao()
        {
            Confirmar();

            var r = await Chamar("major");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("fluxo.tipo-travado", TipoErro.Conflict));
            _fluxo.TipoMudanca.Should().Be(TipoMudanca.Minor);
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("6: Fluxo com Versao: 409 fluxo.tipo-travado")]
        public async Task TravadoPorVersao()
        {
            _fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();

            (await Chamar("major")).Errors[0].Code.Should().Be("fluxo.tipo-travado");
        }

        [Fact, DisplayName("6: Fluxo travado (confirmado ou com número) responde 409 também para o mesmo tipo")]
        public async Task TravadoComMesmoTipo()
        {
            Confirmar();

            (await Chamar("minor")).Errors[0].Code.Should().Be("fluxo.tipo-travado");
        }

        [Fact, DisplayName("6: Entrega encerrada: 409 fluxo.tipo-travado")]
        public async Task EntregaEncerrada()
        {
            _fluxo.Superar(99, T0);
            _entrega.EncerrarSeSuperada().Should().BeTrue();

            (await Chamar("major")).Errors[0].Code.Should().Be("fluxo.tipo-travado");
        }

        [Fact, DisplayName("6: papel sem a ação (Aprovador técnico): 403")]
        public async Task SemPermissao()
        {
            Entrar(false, PapelAplicacao.AprovadorTecnico);

            var r = await Chamar("major");

            r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
            _fluxo.TipoMudanca.Should().Be(TipoMudanca.Minor);
        }

        [Fact, DisplayName("6: sem papel, Entrega inexistente ou Fluxo de outra Entrega: 404")]
        public async Task NaoEncontrada()
        {
            Entrar(false);
            (await Chamar("major")).Errors[0].Type.Should().Be(TipoErro.NotFound);

            Entrar(false, PapelAplicacao.Publicador);
            (await Chamar("major", entregaId: Guid.NewGuid())).Errors[0].Type.Should().Be(TipoErro.NotFound);
            (await Chamar("major", fluxoId: Guid.NewGuid())).Errors[0].Type.Should().Be(TipoErro.NotFound);
        }

        [Theory, DisplayName("6: tipo fora de minor/major: 400, depois da autorização")]
        [InlineData(null)]
        [InlineData("minor,major")]
        [InlineData("Major, Minor")]
        [InlineData("")]
        [InlineData("patch")]
        [InlineData("0")]
        [InlineData("1")]
        public async Task TipoInvalido(string? tipo)
        {
            var r = await Chamar(tipo);

            r.Errors[0].Type.Should().Be(TipoErro.Validation);
            _fluxo.TipoMudanca.Should().Be(TipoMudanca.Minor);

            Entrar(false);
            (await Chamar(tipo)).Errors[0].Type.Should().Be(TipoErro.NotFound);
        }
    }
}
