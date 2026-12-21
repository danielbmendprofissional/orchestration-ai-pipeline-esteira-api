using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Aplicacoes.Commands.DefinirPrazoLimpeza;
using Esteira.Application.Aplicacoes.Queries.Obter;
using Esteira.Application.Entregas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Aplicacoes
{
    // E8b.1 (spec 14, critérios 4 e 11): PUT /aplicacoes/{id}/prazo-limpeza (MOR, mesma operação do teto de custo) e prazoDias no detalhe.
    [Trait("Fatia", "E8b")]
    public class DefinirPrazoLimpezaE8bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAplicacaoRepositorio _repo = Substitute.For<IAplicacaoRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly AplicacaoEntity _app = AplicacaoEntity.Criar("Valuto", "VLT", 42, "valuto").Value;

        public DefinirPrazoLimpezaE8bTests()
        {
            _acesso.ResolverIdAsync(_app.PublicId, Arg.Any<CancellationToken>()).Returns(5L);
            _autorizacao.AutorizarAsync(5, OperacaoAplicacao.EditarTetoCusto, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _repo.ObterAsync(5, Arg.Any<CancellationToken>()).Returns(_app);
        }

        private Task<Result<PrazoLimpezaDto>> Executar(int? dias, Guid? id = null)
            => new DefinirPrazoLimpezaHandler(_acesso, _autorizacao, _repo, _uow, _auditoria)
                .Handle(new DefinirPrazoLimpezaCommand(id ?? _app.PublicId, dias), Ct);

        [Fact, DisplayName("4: MOR define o prazo, recebe {prazoDias} e grava")]
        public async Task Define()
        {
            var r = await Executar(45);

            r.IsSuccess.Should().BeTrue();
            r.Value.PrazoDias.Should().Be(45);
            _app.PrazoLimpezaDias.Should().Be(45);
            await _uow.Received(1).SaveChangesAsync();
        }

        [Fact, DisplayName("4: nulo restaura 30")]
        public async Task Restaura()
        {
            _app.DefinirPrazoLimpeza(100);

            var r = await Executar(null);

            r.Value.PrazoDias.Should().Be(30);
            _app.PrazoLimpezaDias.Should().Be(30);
        }

        [Fact, DisplayName("4: fora de 7 a 365 recusa com aplicacao.prazo-limpeza-invalido, sem auditoria nem gravação")]
        public async Task Invalido()
        {
            var r = await Executar(400);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("aplicacao.prazo-limpeza-invalido");
            _app.PrazoLimpezaDias.Should().Be(30);
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("4: audita Aplicacao/alterou antes -> depois, antes do SaveChanges")]
        public async Task Audita()
        {
            _app.DefinirPrazoLimpeza(10);

            await Executar(60);

            Received.InOrder(() =>
            {
                _auditoria.Registrar("Aplicacao", _app.PublicId, AcaoAuditoria.Alterou,
                    Arg.Is<object?>(o => o != null && o.ToString()!.Contains("PrazoLimpezaDias = 10")),
                    Arg.Is<object?>(o => o != null && o.ToString()!.Contains("PrazoLimpezaDias = 60")),
                    Arg.Any<DadosDoRegistro>());
                _uow.SaveChangesAsync();
            });
        }

        [Fact, DisplayName("4: reaproveita a operação EditarTetoCusto; sem o papel devolve 403 sem alterar")]
        public async Task SemPapel_Mor()
        {
            _autorizacao.AutorizarAsync(5, OperacaoAplicacao.EditarTetoCusto, Arg.Any<CancellationToken>())
                .Returns(Result.Falha(AutorizacaoAplicacao.PapelInsuficiente));

            var r = await Executar(45);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("acesso.papel-insuficiente");
            _app.PrazoLimpezaDias.Should().Be(30);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("4: Aplicação inexistente responde aplicacao.nao-encontrada")]
        public async Task Inexistente()
        {
            var r = await Executar(45, id: Guid.NewGuid());

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("aplicacao.nao-encontrada");
        }

        [Fact, DisplayName("4: perdeu a corrida e o vencedor gravou outro prazo -> 409 aplicacao.conflito")]
        public async Task Corrida_Outro()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            _repo.ObterPrazoLimpezaGravadoAsync(5, Arg.Any<CancellationToken>()).Returns(90);

            var r = await Executar(45);

            var erro = r.Errors.Should().ContainSingle().Subject;
            (erro.Code, erro.Type).Should().Be(("aplicacao.conflito", TipoErro.Conflict));
        }

        [Fact, DisplayName("4: perdeu a corrida mas o vencedor gravou o mesmo prazo -> idempotente")]
        public async Task Corrida_Mesmo()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            _repo.ObterPrazoLimpezaGravadoAsync(5, Arg.Any<CancellationToken>()).Returns(45);

            var r = await Executar(45);

            r.IsSuccess.Should().BeTrue();
            r.Value.PrazoDias.Should().Be(45);
        }

        [Fact, DisplayName("4: perdeu a corrida pedindo o padrão (nulo) e o vencedor gravou 30 -> idempotente")]
        public async Task Corrida_MesmoNulo()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            _repo.ObterPrazoLimpezaGravadoAsync(5, Arg.Any<CancellationToken>()).Returns(30);

            var r = await Executar(null);

            r.IsSuccess.Should().BeTrue();
            r.Value.PrazoDias.Should().Be(30);
        }

        private static async Task<AplicacaoDetalheDto?> Detalhe(IOpcoesDaEntrega? opcoesDaEntrega)
        {
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            var query = Substitute.For<IAplicacaoQuery>();
            var opcoes = Substitute.For<IOpcoesDosAgentes>();
            var id = Guid.NewGuid();
            opcoes.TetoCustoPadraoUsd.Returns(2.00m);
            acesso.ResolverIdAsync(id, Arg.Any<CancellationToken>()).Returns(9L);
            autorizacao.AutorizarAsync(9, OperacaoAplicacao.Ver, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            query.ObterDetalheAsync(9, Arg.Any<CancellationToken>()).Returns(new AplicacaoDetalheDto { Id = id, Nome = "N", Sigla = "S", Grupo = "g", PrazoDias = 45 });

            var r = await new ObterAplicacaoHandler(acesso, autorizacao, query, opcoes, opcoesDaEntrega).Handle(new ObterAplicacaoQuery(id), Ct);
            return r.Value;
        }

        [Fact, DisplayName("4 e 11: o detalhe traz prazoDias com Features:E8b ligada")]
        public async Task Detalhe_Ligada()
        {
            var opcoes = Substitute.For<IOpcoesDaEntrega>();
            opcoes.E8bLigada.Returns(true);

            (await Detalhe(opcoes))!.PrazoDias.Should().Be(45);
        }

        [Fact, DisplayName("11: com Features:E8b desligada o detalhe não traz prazoDias")]
        public async Task Detalhe_Desligada()
        {
            var opcoes = Substitute.For<IOpcoesDaEntrega>();
            opcoes.E8bLigada.Returns(false);

            (await Detalhe(opcoes))!.PrazoDias.Should().BeNull();
            (await Detalhe(null))!.PrazoDias.Should().BeNull();
        }
    }
}
