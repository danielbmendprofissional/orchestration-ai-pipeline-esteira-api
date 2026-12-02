using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Excecoes;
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
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4.5 (critério 18): ao usar o Atalho, uma Ação `comentar-atalho` por Fatia do Fluxo (ADR-0021: o nome do humano no texto).
    [Trait("Fatia", "E4")]
    public class ComentarAtalhoE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10;
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, PessoaId);

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private sealed class OpcoesFalsas(bool ligada) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada { get; } = ligada;
        }

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly ICriadorDeLote _lote = Substitute.For<ICriadorDeLote>();
        private readonly IComentadorDoAtalho _comentador = Substitute.For<IComentadorDoAtalho>();
        private readonly List<AcaoBotEntity> _pedidas = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ComentarAtalhoE4Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", false)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _pedidas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Publicador]));
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            _lote.CriarAsync(Arg.Any<NovoLoteDoAtalho>(), Arg.Any<CancellationToken>()).Returns(Result<int>.Sucesso(0));
            _usuario.Id.Returns("sub-bia");
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Bia Publicadora", "f@x.com", T0), PessoaId));
            _comentador.PedirAsync(default!, default!, default!, default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Result.Sucesso()));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private ComentadorDoAtalho Comentador(bool ligada = true)
            => new(new OpcoesFalsas(ligada), _acoes, _publicador, _auditoria, new RelogioFixo(T0.AddHours(1)));

        private UsarAtalhoHandler Handler(bool comComentador = true) => new(_entregas, _autorizacao, _acesso, _uow, _auditoria, _usuario, new RelogioFixo(T0.AddHours(1)),
            _eventos, _lote, orquestrador: null, pessoas: _pessoas, comentador: comComentador ? _comentador : null);

        private static UsarAtalhoCommand Comando() => new(Guid.Empty, Guid.Empty, "Diretoria Executiva", "ordem da diretoria para o hotfix", false, null);

        [Fact, DisplayName("18: uma Ação comentar-atalho por Fatia do Fluxo, com o nome de quem usou, de quem ordenou e o motivo no texto")]
        public async Task UmaAcaoPorFatia()
        {
            var r = await Comentador().PedirAsync(Contexto, _fluxo, "Diretoria Executiva", "ordem da diretoria para o hotfix", "Bia Publicadora", Ct);

            r.IsSuccess.Should().BeTrue();
            _pedidas.Should().HaveCount(2);
            _pedidas.Select(a => a.FatiaCodigo).Should().BeEquivalentTo("B2", "B3");
            _pedidas.Should().OnlyContain(a => a.Tipo == TipoAcaoBot.ComentarAtalho && a.Estado == EstadoAcaoBot.Pedida
                && a.AplicacaoId == AppId && a.ProjetoId == ProjetoId && a.PedidaPorPessoaId == PessoaId);
            _pedidas.Should().OnlyContain(a => a.Comentario!.Contains("Bia Publicadora") && a.Comentario.Contains("Diretoria Executiva")
                && a.Comentario.Contains("ordem da diretoria para o hotfix"));
            _pedidas.Select(a => a.ChaveIdempotencia).Distinct().Should().HaveCount(2);
            foreach (var a in _pedidas)
                await _publicador.Received(1).Publish(
                    Arg.Is<AcaoBotPedida>(m => m.AcaoId == a.PublicId && m.Tipo == "comentar-atalho" && m.FatiaCodigo == a.FatiaCodigo && m.ChaveIdempotencia == a.ChaveIdempotencia),
                    Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("18: a chave da Ação carrega o Fluxo: o Atalho em outro Fluxo da mesma Fatia não colide")]
        public async Task ChaveDoFluxo()
        {
            await Comentador().PedirAsync(Contexto, _fluxo, "Diretoria", "ordem da diretoria para o hotfix", "Bia", Ct);
            var primeira = _pedidas.Select(a => a.ChaveIdempotencia).ToList();
            _pedidas.Clear();

            var outro = Id(_entrega.Fluxos[0], 31);
            await Comentador().PedirAsync(Contexto, outro, "Diretoria", "ordem da diretoria para o hotfix", "Bia", Ct);

            _pedidas.Select(a => a.ChaveIdempotencia).Should().NotIntersectWith(primeira);
        }

        [Fact, DisplayName("20: Features:E4 desligada: nenhuma Ação comentar-atalho é gravada (comportamento da E3)")]
        public async Task FlagDesligada()
        {
            var r = await Comentador(ligada: false).PedirAsync(Contexto, _fluxo, "Diretoria", "ordem da diretoria para o hotfix", "Bia", Ct);

            r.IsSuccess.Should().BeTrue();
            _pedidas.Should().BeEmpty();
            await _publicador.DidNotReceiveWithAnyArgs().Publish(default(AcaoBotPedida)!, default);
        }

        [Fact, DisplayName("18: o Atalho pede os comentários dentro da transação, com quem ordenou, o motivo e o nome de quem usou")]
        public async Task HandlerPedeOsComentarios()
        {
            var ordem = new List<string>();
            _uow.BeginTransactionAsync().Returns(_ => { ordem.Add("begin"); return Task.CompletedTask; });
            _uow.CommitAsync().Returns(_ => { ordem.Add("commit"); return Task.CompletedTask; });
            _comentador.PedirAsync(default!, default!, default!, default!, default!, default)
                .ReturnsForAnyArgs(_ => { ordem.Add("comentador"); return Task.FromResult(Result.Sucesso()); });
            var comando = Comando() with { EntregaId = _entrega.PublicId, FluxoId = _fluxo.PublicId };

            var r = await Handler().Handle(comando, Ct);

            r.IsSuccess.Should().BeTrue();
            ordem.Should().Equal("begin", "comentador", "commit");
            await _comentador.Received(1).PedirAsync(Contexto, _fluxo, "Diretoria Executiva", "ordem da diretoria para o hotfix", "Bia Publicadora", Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("18: Atalho repetido (as Etapas já estavam puladas) não pede comentário de novo")]
        public async Task AtalhoRepetido()
        {
            var comando = Comando() with { EntregaId = _entrega.PublicId, FluxoId = _fluxo.PublicId };
            (await Handler().Handle(comando, Ct)).IsSuccess.Should().BeTrue();
            _comentador.ClearReceivedCalls();

            (await Handler().Handle(comando, Ct)).IsSuccess.Should().BeTrue();

            await _comentador.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default!, default);
        }

        [Fact, DisplayName("18: falha ao pedir o comentário desfaz o Atalho inteiro (rollback) e devolve o erro")]
        public async Task FalhaDesfaz()
        {
            _comentador.PedirAsync(default!, default!, default!, default!, default!, default)
                .ReturnsForAnyArgs(Task.FromResult(Result.Falha(new Erro("fatia.comentario-invalido", "x", TipoErro.Validation))));
            var comando = Comando() with { EntregaId = _entrega.PublicId, FluxoId = _fluxo.PublicId };

            var r = await Handler().Handle(comando, Ct);

            r.Errors[0].Code.Should().Be("fatia.comentario-invalido");
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("18: sem o comentador (E3 pura) o Atalho segue como antes")]
        public async Task SemComentador()
        {
            var comando = Comando() with { EntregaId = _entrega.PublicId, FluxoId = _fluxo.PublicId };

            var r = await Handler(comComentador: false).Handle(comando, Ct);

            r.IsSuccess.Should().BeTrue();
            await _comentador.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default!, default);
        }
    }
}
