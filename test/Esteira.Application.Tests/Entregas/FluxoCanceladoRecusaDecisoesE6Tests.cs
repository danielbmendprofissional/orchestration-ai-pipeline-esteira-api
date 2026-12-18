using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Excecoes;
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
    // E6.5 (critério 18): Fluxo cancelado (ou revertido) não aceita decisão humana (aprovar, reprovar, confirmar produção, Atalho): 409 fluxo.cancelado antes
    // de qualquer gravação; as permissões do Fluxo cancelado vêm zeradas.
    [Trait("Fatia", "E6")]
    public class FluxoCanceladoRecusaDecisoesE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Agora = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly ICriadorDeLote _lote = Substitute.For<ICriadorDeLote>();
        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public FluxoCanceladoRecusaDecisoesE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _acesso.ObterPublicIdAsync(7, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            _usuario.Id.Returns("sub-bia");
            _usuario.Nome.Returns("Fulana");
            _usuario.EhMor.Returns(true);
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), 4));
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            _orquestrador.Ativo.Returns(true);
            var ok = Task.FromResult(Result.Sucesso());
            _orquestrador.AoAprovarAsync(default!, default!, default!, default).ReturnsForAnyArgs(ok);
            _orquestrador.AoConfirmarProducaoAsync(default!, default!, default).ReturnsForAnyArgs(ok);
            _orquestrador.AoSairDoHmlAsync(default!, default!, default).ReturnsForAnyArgs(ok);
            _lote.CriarAsync(default!, default).ReturnsForAnyArgs(Result<int>.Sucesso(0));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        // qa aguardando aprovação e Fluxo cancelado depois (a Entrega segue aberta: há outro Fluxo vivo).
        private void Superado()
        {
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(1, T0.AddMinutes(1));
            qa.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
            _fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo com mais de dez caracteres", "sub-x", "Fulano", T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
        }

        private DecidirEtapaHandler Decisor() => new(_entregas, _autorizacao, _acesso, _pessoas, _uow, _auditoria, _usuario, new RelogioFixo(Agora), _eventos,
            orquestrador: _orquestrador);

        private void NadaGravado()
        {
            _uow.ReceivedCalls().Should().BeEmpty("a recusa vem antes de qualquer gravação ou transação");
            _auditoria.ReceivedCalls().Should().BeEmpty();
            _orquestrador.ReceivedCalls().Where(c => c.GetMethodInfo().Name != "get_Ativo").Should().BeEmpty();
        }

        [Fact, DisplayName("E6.5: aprovar Fluxo cancelado é 409 fluxo.cancelado, sem gravar")]
        public async Task Aprovar()
        {
            Superado();

            var r = await Decisor().Handle(new AprovarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa", null), Ct);

            r.IsSuccess.Should().BeFalse("Fluxo cancelado não aceita decisão");
            r.Errors[0].Code.Should().Be("fluxo.cancelado");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            NadaGravado();
        }

        [Fact, DisplayName("E6.5: reprovar Fluxo cancelado é 409 fluxo.cancelado, sem gravar")]
        public async Task Reprovar()
        {
            Superado();

            var r = await Decisor().Handle(new ReprovarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa", "motivo com mais de dez caracteres"), Ct);

            r.IsSuccess.Should().BeFalse("Fluxo cancelado não aceita decisão");
            r.Errors[0].Code.Should().Be("fluxo.cancelado");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            NadaGravado();
        }

        [Fact, DisplayName("E6.5: confirmar a produção de Fluxo cancelado é 409 fluxo.cancelado, sem gravar")]
        public async Task Confirmar()
        {
            Superado();

            var r = await Decisor().Handle(new ConfirmarProducaoCommand(_entrega.PublicId, _fluxo.PublicId, null), Ct);

            r.IsSuccess.Should().BeFalse("Fluxo cancelado não aceita decisão");
            r.Errors[0].Code.Should().Be("fluxo.cancelado");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            NadaGravado();
        }

        [Fact, DisplayName("E6.5: Atalho em Fluxo cancelado é 409 fluxo.cancelado, sem gravar")]
        public async Task Atalho()
        {
            Superado();
            var atalho = new UsarAtalhoHandler(_entregas, _autorizacao, _acesso, _uow, _auditoria, _usuario, new RelogioFixo(Agora), _eventos, _lote,
                orquestrador: _orquestrador, pessoas: _pessoas);

            var r = await atalho.Handle(new UsarAtalhoCommand(_entrega.PublicId, _fluxo.PublicId, "Diretoria", new string('m', 10), false, null), Ct);

            r.IsSuccess.Should().BeFalse("Fluxo cancelado não aceita decisão");
            r.Errors[0].Code.Should().Be("fluxo.cancelado");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            NadaGravado();
        }

        [Fact, DisplayName("E6.5: permissões do Fluxo cancelado vêm todas zeradas (aprovar, reprovar, confirmar, Atalho, Substituir, Reexecutar)")]
        public void PermissoesZeradas()
        {
            Superado();

            var p = PermissoesDoFluxo.Calcular(_fluxo, new AcessoAplicacao(true, []), leitorAbriu: false, e3Ligada: true, e4Ligada: true, naFilaDoHml: true);

            p.Should().Be(new PermissoesDoFluxoDto(false, false, false, false, false, false, false));
        }

        [Fact, DisplayName("E6.5: Reexecutar uma Etapa falhou de Fluxo revertido não é oferecido (permissões zeradas)")]
        public void ReverterIgnoraReexecutar()
        {
            var prd = _fluxo.Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(1, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            prd.AplicarStatusDaPipeline("failed", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            _fluxo.RegistrarReversao(500, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();

            var p = PermissoesDoFluxo.Calcular(_fluxo, new AcessoAplicacao(true, []), leitorAbriu: false, e3Ligada: true, e4Ligada: true, naFilaDoHml: true);

            p.PodeReexecutar.Should().BeFalse();
            p.PodeSubstituir.Should().BeFalse();
        }
    }
}
