using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E6 review: Fluxo cancelado não aceita gerar nem editar Notas (como o Superado) e a leitura não oferece escrita.
    [Trait("Fatia", "E6")]
    public class FluxoCanceladoNotasE6Tests
    {
        private const long AppId = 7, FluxoIdBanco = 30;
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IEntregaQuery _query = Substitute.For<IEntregaQuery>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly INotasQuery _notasQuery = Substitute.For<INotasQuery>();
        private readonly INotasRepositorio _notas = Substitute.For<INotasRepositorio>();
        private readonly IGeradorDeNotas _gerador = Substitute.For<IGeradorDeNotas>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public FluxoCanceladoNotasE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], FluxoIdBanco);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);
            _fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();
            _fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo do cancelamento", "sub-c", "Cancelador", T0.AddMinutes(9)).IsSuccess.Should().BeTrue();

            _query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(_entrega, Guid.NewGuid(), "App", "Fulano", []));
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _notasQuery.ObterAsync(FluxoIdBanco, Arg.Any<CancellationToken>()).Returns(new NotasLidas([], null));
            _notas.ObterPorCodigoAsync(FluxoIdBanco, "B2", Arg.Any<CancellationToken>())
                .Returns(Id(NotaDeEntregaEntity.Criar(FluxoIdBanco, "B2", "Titulo", "Texto.", T0).Value, 50));
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        [Fact, DisplayName("a leitura das Notas de Fluxo cancelado não oferece escrita (podeEditar e podeRegenerar falsos)")]
        public async Task LeituraSemEscrita()
        {
            var r = await new ObterNotasHandler(_query, _autorizacao, _notasQuery).Handle(new ObterNotasQuery(_entrega.PublicId, _fluxo.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Permissoes.Should().Be(new PermissoesDasNotasDto(false, false));
        }

        [Fact, DisplayName("gerar Notas de Fluxo cancelado recusa 409 fluxo.cancelado e não gera")]
        public async Task GerarRecusa()
        {
            var r = await new GerarNotasHandler(_entregas, _autorizacao, _gerador).Handle(new GerarNotasCommand(_entrega.PublicId, _fluxo.PublicId), Ct);

            r.Errors.Should().ContainSingle().Which.Should().Be(OrquestracaoErros.FluxoCancelado);
            await _gerador.DidNotReceiveWithAnyArgs().GerarAsync(default, default!, default);
        }

        [Fact, DisplayName("editar Nota de Fluxo cancelado recusa 409 fluxo.cancelado e não grava")]
        public async Task EditarRecusa()
        {
            var uow = Substitute.For<IUnitOfWork>();
            var h = new EditarNotaHandler(_entregas, _autorizacao, _notas, uow, Substitute.For<IAuditoria>(), Substitute.For<IUsuarioAtual>(), TimeProvider.System);

            var r = await h.Handle(new EditarNotaCommand(_entrega.PublicId, _fluxo.PublicId, "B2", "Texto novo.", 1), Ct);

            r.Errors.Should().ContainSingle().Which.Should().Be(OrquestracaoErros.FluxoCancelado);
            await uow.DidNotReceive().SaveChangesAsync();
        }
    }
}
