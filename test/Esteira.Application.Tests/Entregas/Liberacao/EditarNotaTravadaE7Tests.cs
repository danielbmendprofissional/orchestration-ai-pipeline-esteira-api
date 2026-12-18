using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.2 (critério 17): editar e regenerar a Nota travada pela Liberação respondem 409 nota.travada, sem tocar o GitLab nem gravar.
    [Trait("Fatia", "E7")]
    public class EditarNotaTravadaE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, FluxoIdBanco = 30;

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly INotasRepositorio _notas = Substitute.For<INotasRepositorio>();
        private readonly IGeradorDeNotas _gerador = Substitute.For<IGeradorDeNotas>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;
        private readonly NotaDeEntregaEntity _b2, _b3;

        public EditarNotaTravadaE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], FluxoIdBanco);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);

            _b2 = Id(NotaDeEntregaEntity.Criar(FluxoIdBanco, "B2", "Result pattern", "Erros viram Result.", T0).Value, 50);
            _b3 = Id(NotaDeEntregaEntity.Criar(FluxoIdBanco, "B3", "Sessão", "Login.", T0).Value, 51);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _notas.ObterPorCodigoAsync(FluxoIdBanco, "B2", Arg.Any<CancellationToken>()).Returns(_b2);
            _notas.ObterPorCodigoAsync(FluxoIdBanco, "B3", Arg.Any<CancellationToken>()).Returns(_b3);
            _gerador.MontarAsync(AppId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<NotaMontada>.Sucesso(new NotaMontada("Novo", "Novo texto")));
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            _b2.Travar(T0).IsSuccess.Should().BeTrue();
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private Task<Result> Editar(string codigo)
            => new EditarNotaHandler(_entregas, _autorizacao, _notas, _uow, _auditoria, _usuario, TimeProvider.System)
                .Handle(new EditarNotaCommand(_entrega.PublicId, _fluxo.PublicId, codigo, "Texto novo", 1), Ct);

        private Task<Result> Regenerar(string codigo)
            => new RegenerarNotaHandler(_entregas, _autorizacao, _notas, _gerador, _uow, _auditoria, _usuario)
                .Handle(new RegenerarNotaCommand(_entrega.PublicId, _fluxo.PublicId, codigo), Ct);

        [Fact, DisplayName("17: editar a Nota travada: 409 nota.travada, nada gravado nem auditado")]
        public async Task EditarTravada()
        {
            var r = await Editar("B2");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("nota.travada", TipoErro.Conflict));
            _b2.Texto.Should().Be("Erros viram Result.");
            await _uow.DidNotReceive().SaveChangesAsync();
            _auditoria.ReceivedCalls().Should().BeEmpty();
        }

        [Fact, DisplayName("17: regenerar a Nota travada: 409 nota.travada antes de consultar o GitLab")]
        public async Task RegenerarTravada()
        {
            var r = await Regenerar("B2");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("nota.travada", TipoErro.Conflict));
            await _gerador.DidNotReceiveWithAnyArgs().MontarAsync(default, default!, default);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("17: Notas das Fatias não selecionadas continuam editáveis e regeneráveis")]
        public async Task NaoSelecionadaContinuaEditavel()
        {
            (await Editar("B3")).IsSuccess.Should().BeTrue();
            (await Regenerar("B3")).IsSuccess.Should().BeTrue();
        }
    }
}
