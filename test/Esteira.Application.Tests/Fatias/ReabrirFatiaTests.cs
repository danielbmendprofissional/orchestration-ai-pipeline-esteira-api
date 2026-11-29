using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // P2c.2, critérios 4, 5 e 9: Reabrir. Uma Ação por repositório com MR fechada (a de maior iid), API primeiro, sem texto.
    [Trait("Fatia", "P2c")]
    public class ReabrirFatiaTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5;

        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly List<AcaoBotEntity> _adicionadas = [];
        private readonly Guid _appPublicId = Guid.NewGuid();
        private readonly AplicacaoNoPainel _app;
        private long _proximoId = 100;

        public ReabrirFatiaTests()
        {
            _app = new AplicacaoNoPainel(_appPublicId, "Valuto", "VAL", "g/valuto", 10, "g/valuto/ws",
                [new ProjetoNoPainel(RepositorioFatia.Api, 20, "g/valuto/api", 71), new ProjetoNoPainel(RepositorioFatia.Frontend, 30, "g/valuto/front", 72)]);
            _usuario.Id.Returns("sub-1");
            _acesso.ResolverIdAsync(_appPublicId, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.AutorizarAsync(AppId, OperacaoAplicacao.DecidirFatia, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _apps.ListarVisiveisAsync("sub-1", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns([_app]);
            _pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>()).Returns(Definir(PessoaEntity.Criar("sub-1", "Ana", "a@x.com", DateTime.UtcNow), 9));
            // Em correção: a API tem duas MRs fechadas (!2 e !4) e uma mergeada (!1); o front tem uma fechada (!7).
            Fresco(Ok(Fatia("P2c", EstadoDaFatia.EmRevisao, true,
                Mr(RepositorioFatia.Api, 2, "closed"), Mr(RepositorioFatia.Api, 4, "closed"), Mr(RepositorioFatia.Frontend, 7, "closed"))));
            _acoes.ListarDaFatiaAsync(AppId, "P2c", Arg.Any<CancellationToken>()).Returns(Array.Empty<AcaoBotEntity>());
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _adicionadas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var a in _adicionadas.Where(a => a.Id == 0))
                    Definir(a, _proximoId++);
                return Task.FromResult(1);
            });
        }

        private static T Definir<T>(T e, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        private static MrDaGaveta Mr(RepositorioFatia repo, long iid, string estado)
            => new(repo, iid, "P2c — Reabrir", estado, "feature/p2c-x", null);

        private static FatiaLida Fatia(string codigo, EstadoDaFatia estado, bool emCorrecao, params MrDaGaveta[] mrs) => new(
            codigo, "Reabrir", "—", true, [RepositorioFatia.Api, RepositorioFatia.Frontend], "alto", true, "specs/x.md", 7,
            new ResultadoDeEstado(estado, null, emCorrecao, false), false, new DetalheDaFatia(null, null, [], [], mrs));

        private static ResultadoDoPainel Ok(params FatiaLida[] fatias) => new("x", SituacaoDoPainel.Ok, fatias, DateTimeOffset.UtcNow, false, null);

        private void Fresco(ResultadoDoPainel r) => _painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(r);

        private Task<Result<AcoesPedidasDto>> Executar(string codigo = "P2c")
            => new ReabrirFatiaHandler(new PreparadorDeDecisao(_acesso, _autorizacao, _apps, _painel, _usuario),
                    _pessoas, _acoes, _uow, _auditoria, _publicador, TimeProvider.System)
                .Handle(new ReabrirFatiaCommand(_appPublicId, codigo), Ct);

        private void NadaGravado()
        {
            _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            _publicador.DidNotReceiveWithAnyArgs().Publish(default(AcaoBotPedida)!, default);
            _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("4: grava uma Ação reabrir pedida por repositório (a MR fechada de maior iid), sem comentário; audita sem texto e publica AcaoBotPedida")]
        public async Task Grava_audita_e_publica()
        {
            var r = await Executar();

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Select(a => (a.ProjetoId, a.MrIid)).Should().Equal((71L, 4L), (72L, 7L));
            _adicionadas.Should().OnlyContain(a => a.Tipo == TipoAcaoBot.Reabrir && a.Estado == EstadoAcaoBot.Pedida && a.PedidaPorPessoaId == 9 && a.Comentario == null);
            _adicionadas[0].ChaveIdempotencia.Should().Be("5:P2c:reabrir:71:4:1");
            r.Value.Acoes.Select(a => a.Repositorio).Should().Equal("api", "frontend");
            r.Value.Acoes.Should().OnlyContain(a => a.Tipo == "reabrir" && a.Estado == "pedida");
            _auditoria.Received(2).Registrar("AcaoBot", Arg.Any<Guid>(), AcaoAuditoria.Criou, Arg.Is<object?>(o => o == null), Arg.Is<object?>(o => o != null),
                Arg.Is<DadosDoRegistro>(d => d.Motivo == null && d.Categoria == CategoriaAuditoria.Fatias));
            await _publicador.Received(1).Publish(
                Arg.Is<AcaoBotPedida>(m => m.AcaoId == _adicionadas[0].PublicId && m.Tipo == "reabrir" && m.ChaveIdempotencia == _adicionadas[0].ChaveIdempotencia),
                Arg.Any<CancellationToken>());
            await _publicador.Received(2).Publish(Arg.Any<AcaoBotPedida>(), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("4: a auditoria não carrega texto algum")]
        public async Task Auditoria_sem_texto()
        {
            var depois = new List<string>();
            _auditoria.When(a => a.Registrar(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>()))
                .Do(c => depois.Add(JsonSerializer.Serialize(c.ArgAt<object?>(4))));

            await Executar();

            depois.Should().HaveCount(2).And.OnlyContain(j => j.Contains("reabrir") && !j.Contains("Comentario"));
        }

        [Fact, DisplayName("4: tudo na mesma transação (abre, grava e confirma)")]
        public async Task Mesma_transacao()
        {
            await Executar();

            Received.InOrder(() =>
            {
                _uow.BeginTransactionAsync();
                _uow.SaveChangesAsync(); // Id da Ação da API
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
        }

        [Fact, DisplayName("4: a Ação do front depende da da API")]
        public async Task Front_depende_da_api()
        {
            await Executar();

            _adicionadas.Single(a => a.ProjetoId == 71).DependeDeAcaoId.Should().BeNull();
            _adicionadas.Single(a => a.ProjetoId == 72).DependeDeAcaoId.Should().Be(_adicionadas.Single(a => a.ProjetoId == 71).Id);
        }

        [Fact, DisplayName("4: repositório que já tem MR aberta ou mergeada não entra no alvo")]
        public async Task Repositorio_com_mr_aberta_ou_mergeada_fica_de_fora()
        {
            Fresco(Ok(Fatia("P2c", EstadoDaFatia.EmRevisao, true,
                Mr(RepositorioFatia.Api, 4, "closed"), Mr(RepositorioFatia.Api, 5, "opened"), Mr(RepositorioFatia.Frontend, 7, "closed"), Mr(RepositorioFatia.Frontend, 9, "merged"))));

            var r = await Executar();

            r.IsSuccess.Should().BeFalse();
            r.Errors.Should().ContainSingle().Which.Code.Should().Be("fatia.sem-mr-fechada");
        }

        [Fact, DisplayName("4: com uma MR aberta num repositório e a fechada no outro, reabre só a fechada")]
        public async Task Reabre_so_o_repositorio_sem_mr_aberta()
        {
            Fresco(Ok(Fatia("P2c", EstadoDaFatia.EmRevisao, true,
                Mr(RepositorioFatia.Api, 4, "closed"), Mr(RepositorioFatia.Api, 5, "opened"), Mr(RepositorioFatia.Frontend, 7, "closed"))));

            var r = await Executar();

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Select(a => (a.ProjetoId, a.MrIid)).Should().Equal((72L, 7L));
            _adicionadas[0].DependeDeAcaoId.Should().BeNull();
        }

        [Theory, DisplayName("5: sem Fatia em correção com MR fechada recusa (fatia.sem-mr-fechada, 409) sem gravar")]
        [InlineData(EstadoDaFatia.EmRevisao, false, "closed")]   // em revisão normal, MR aberta
        [InlineData(EstadoDaFatia.EmRevisao, true, "merged")]    // sem MR fechada
        [InlineData(EstadoDaFatia.EmExecucao, true, "closed")]   // fora de Em revisão
        [InlineData(EstadoDaFatia.ProntaParaEntrega, false, "closed")]
        public async Task Fora_de_correcao(EstadoDaFatia estado, bool emCorrecao, string estadoDaMr)
        {
            Fresco(Ok(Fatia("P2c", estado, emCorrecao, Mr(RepositorioFatia.Api, 4, estadoDaMr))));

            var r = await Executar();

            var erro = r.Errors.Should().ContainSingle().Subject;
            (erro.Code, erro.Type).Should().Be(("fatia.sem-mr-fechada", TipoErro.Conflict));
            NadaGravado();
        }

        [Fact, DisplayName("5: código fora do mapa é fatia.nao-encontrada")]
        public async Task Fatia_inexistente()
        {
            var r = await Executar("ZZ9");

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("fatia.nao-encontrada");
            NadaGravado();
        }

        [Theory, DisplayName("5: sem papel (404) ou sem a operação (403) recusa antes de ler o GitLab e de gravar")]
        [InlineData(TipoErro.NotFound, "aplicacao.nao-encontrada")]
        [InlineData(TipoErro.Forbidden, "acesso.papel-insuficiente")]
        public async Task Autorizacao_recusa(TipoErro tipo, string codigo)
        {
            _autorizacao.AutorizarAsync(AppId, OperacaoAplicacao.DecidirFatia, Arg.Any<CancellationToken>()).Returns(Result.Falha(new Erro(codigo, "x", tipo)));

            var r = await Executar();

            r.Errors.Should().ContainSingle().Which.Code.Should().Be(codigo);
            await _painel.DidNotReceiveWithAnyArgs().ObterFrescoAsync(default!, default);
            NadaGravado();
        }

        [Theory, DisplayName("9: Aprovar, Reprovar ou Reabrir pedida/executando recusa o Reabrir (fatia.decisao-em-andamento, 409) sem gravar")]
        [InlineData(TipoAcaoBot.Aprovar, EstadoAcaoBot.Pedida)]
        [InlineData(TipoAcaoBot.Aprovar, EstadoAcaoBot.Executando)]
        [InlineData(TipoAcaoBot.Reprovar, EstadoAcaoBot.Pedida)]
        [InlineData(TipoAcaoBot.Reprovar, EstadoAcaoBot.Executando)]
        [InlineData(TipoAcaoBot.Reabrir, EstadoAcaoBot.Pedida)]
        [InlineData(TipoAcaoBot.Reabrir, EstadoAcaoBot.Executando)]
        public async Task Decisao_em_andamento(TipoAcaoBot tipo, EstadoAcaoBot estado)
        {
            // Outra MR (iid 3): um Reabrir da mesma MR cairia no duplo clique, não aqui.
            _acoes.ListarDaFatiaAsync(AppId, "P2c", Arg.Any<CancellationToken>()).Returns([AcaoExistente(71, 3, estado, 1, tipo)]);

            var r = await Executar();

            var erro = r.Errors.Should().ContainSingle().Subject;
            (erro.Code, erro.Type).Should().Be(("fatia.decisao-em-andamento", TipoErro.Conflict));
            NadaGravado();
        }

        [Theory, DisplayName("9: decisão que falhou ou foi cancelada não bloqueia; o Reabrir segue com a tentativa seguinte")]
        [InlineData(EstadoAcaoBot.Falhou)]
        [InlineData(EstadoAcaoBot.Cancelada)]
        public async Task Decisao_encerrada_nao_bloqueia(EstadoAcaoBot estado)
        {
            _acoes.ListarDaFatiaAsync(AppId, "P2c", Arg.Any<CancellationToken>())
                .Returns([AcaoExistente(71, 4, estado, 1, TipoAcaoBot.Reabrir), AcaoExistente(71, 4, estado, 2, TipoAcaoBot.Aprovar)]);

            var r = await Executar();

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Single(a => a.ProjetoId == 71).ChaveIdempotencia.Should().Be("5:P2c:reabrir:71:4:2");
            _adicionadas.Single(a => a.ProjetoId == 72).ChaveIdempotencia.Should().Be("5:P2c:reabrir:72:7:1");
        }

        [Fact, DisplayName("8: duplo clique no Reabrir cai na mesma chave e devolve a primeira Ação sem gravar nem publicar de novo")]
        public async Task Duplo_clique_mesma_chave()
        {
            _acoes.ListarDaFatiaAsync(AppId, "P2c", Arg.Any<CancellationToken>())
                .Returns([AcaoExistente(71, 4, EstadoAcaoBot.Pedida, 1, TipoAcaoBot.Reabrir)]);
            foreach (var (chave, p, m) in new[] { ("5:P2c:reabrir:71:4:1", 71L, 4L), ("5:P2c:reabrir:72:7:1", 72L, 7L) })
                _acoes.ObterPorChaveAsync(chave, Arg.Any<CancellationToken>()).Returns(AcaoExistente(p, m, EstadoAcaoBot.Pedida, 1, TipoAcaoBot.Reabrir));

            var r = await Executar();

            r.IsSuccess.Should().BeTrue();
            r.Value.Acoes.Should().HaveCount(2);
            NadaGravado();
        }

        [Fact, DisplayName("8: violação 23505 da chave desfaz a transação e devolve as Ações que ganharam")]
        public async Task Violacao_de_unicidade_devolve_a_primeira()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ViolacaoDeUnicidadeException("IX_AcaoBot_ChaveIdempotencia"));
            var vencedoras = new Dictionary<string, AcaoBotEntity>
            {
                ["5:P2c:reabrir:71:4:1"] = AcaoExistente(71, 4, EstadoAcaoBot.Pedida, 1, TipoAcaoBot.Reabrir),
                ["5:P2c:reabrir:72:7:1"] = AcaoExistente(72, 7, EstadoAcaoBot.Pedida, 1, TipoAcaoBot.Reabrir)
            };
            var primeiraLeitura = true;
            _acoes.ObterPorChaveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c =>
            {
                if (primeiraLeitura && c.Arg<string>() == "5:P2c:reabrir:71:4:1")
                {
                    primeiraLeitura = false;
                    return Task.FromResult<AcaoBotEntity?>(null);
                }

                return Task.FromResult<AcaoBotEntity?>(vencedoras[c.Arg<string>()]);
            });

            var r = await Executar();

            r.IsSuccess.Should().BeTrue();
            r.Value.Acoes.Select(a => a.Id).Should().BeEquivalentTo(vencedoras.Values.Select(a => a.PublicId));
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("Pessoa que ainda não entrou na Esteira não tem Ação gravada (acesso.pessoa-nao-registrada)")]
        public async Task Pessoa_nao_registrada()
        {
            _pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>()).Returns((PessoaEntity?)null);

            var r = await Executar();

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("acesso.pessoa-nao-registrada");
            NadaGravado();
        }

        private static AcaoBotEntity AcaoExistente(long projeto, long mr, EstadoAcaoBot estado, int tentativa, TipoAcaoBot tipo)
        {
            var acao = AcaoBotEntity.Criar(AppId, "P2c", projeto, mr, tipo, tentativa, null, 9, tipo == TipoAcaoBot.Reprovar ? "x" : null, DateTime.UtcNow).Value;
            Definir(acao, 500 + tentativa);
            typeof(AcaoBotEntity).GetProperty(nameof(AcaoBotEntity.Estado))!.SetValue(acao, estado);
            return acao;
        }
    }
}
