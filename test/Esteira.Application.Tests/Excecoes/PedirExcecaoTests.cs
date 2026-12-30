using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Excecoes;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Esteira.Application.Tests.Excecoes.CenarioDeExcecao;

namespace Esteira.Application.Tests.Excecoes
{
    // E2b.3, critérios 15 e 16 (+ regras de pedir da spec 04-excecoes.md): portas substituídas.
    [Trait("Fatia", "E2b")]
    public class PedirExcecaoTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly CenarioDeExcecao _c;

        public PedirExcecaoTests() => _c = new CenarioDeExcecao(papeis: PapelAplicacao.Membro);

        private PedirExcecaoHandler Handler()
            => new(_c.Acesso, _c.Autorizacao, _c.Repo, _c.Query, _c.Uow, _c.Auditoria, _c.Usuario, _c.Relogio);

        [Fact, DisplayName("Qualquer papel na Aplicação pede: grava pendente com o Achado do servidor e quem pediu")]
        public async Task QualquerPapelPede()
        {
            ExcecaoEntity? gravada = null;
            await _c.Repo.AdicionarAsync(Arg.Do<ExcecaoEntity>(e => gravada = e), Arg.Any<CancellationToken>());

            var r = await Handler().Handle(Pedido(), Ct);

            r.IsSuccess.Should().BeTrue();
            gravada.Should().NotBeNull();
            gravada!.Estado.Should().Be(EstadoExcecao.Pendente);
            gravada.AplicacaoId.Should().Be(AplicacaoId);
            gravada.ChaveDoTipo.Should().Be("opengrep:csharp.sqli");
            gravada.AchadoTitulo.Should().Be("SQL injection");
            gravada.AchadoFonte.Should().Be("opengrep");
            gravada.AchadoSeveridade.Should().Be(SeveridadeAchado.Alta);
            gravada.PedidaPorSub.Should().Be("sub-bia");
            gravada.PedidaPorNome.Should().Be("Bia");
            await _c.Uow.Received(1).SaveChangesAsync();
            r.Value.Id.Should().Be(gravada.PublicId);
        }

        [Fact, DisplayName("15: pedir grava na Auditoria, categoria Excecao, com motivo e a Aplicação do registro")]
        public async Task AuditaOPedido()
        {
            ExcecaoEntity? gravada = null;
            await _c.Repo.AdicionarAsync(Arg.Do<ExcecaoEntity>(e => gravada = e), Arg.Any<CancellationToken>());

            await Handler().Handle(Pedido(), Ct);

            _c.Auditoria.Received(1).Registrar("Excecao", gravada!.PublicId, AcaoAuditoria.Criou, Arg.Is<object?>(o => o == null), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Excecao && d.AplicacaoId == AplicacaoId && d.Motivo == Motivo20));
        }

        [Fact, DisplayName("Sem papel e sem MOR: 404 aplicacao.nao-encontrada, nada gravado")]
        public async Task SemPapel()
        {
            _c.Entrar("sub-x", "X", false);

            var r = await Handler().Handle(Pedido(), Ct);

            r.Errors[0].Code.Should().Be("aplicacao.nao-encontrada");
            r.Errors[0].Type.Should().Be(TipoErro.NotFound);
            await _c.Repo.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            await _c.Uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("Aplicação inexistente responde o mesmo 404 de quem não tem papel")]
        public async Task AplicacaoInexistente()
        {
            _c.Acesso.ResolverIdAsync(AplicacaoPublicId, Arg.Any<CancellationToken>()).Returns((long?)null);

            var r = await Handler().Handle(Pedido(), Ct);

            r.Errors[0].Code.Should().Be("aplicacao.nao-encontrada");
        }

        [Fact, DisplayName("Achado que a Esteira não recebeu: 422 excecao.achado-desconhecido")]
        public async Task AchadoDesconhecido()
        {
            var r = await Handler().Handle(Pedido(chave: "opengrep:inventada"), Ct);

            r.Errors[0].Code.Should().Be("excecao.achado-desconhecido");
            r.Errors[0].Type.Should().Be(TipoErro.Failure);
            await _c.Uow.DidNotReceive().SaveChangesAsync();
        }

        [Theory, DisplayName("Corpo inválido: 422 excecao.corpo-invalido, sem gravar nada")]
        [InlineData("tipo-inexistente", "qa", 30, 20)]
        [InlineData("risco-aceito", "review", 30, 20)]
        [InlineData("risco-aceito", "qa,qa", 30, 20)]
        [InlineData("risco-aceito", "qa", 91, 20)]
        [InlineData("falso-positivo", "qa", 181, 20)]
        [InlineData("risco-aceito", "qa", 0, 20)]
        [InlineData("risco-aceito", "qa", 30, 5)]
        public async Task CorpoInvalido(string tipo, string ambientes, int dias, int tamanhoDoMotivo)
        {
            var r = await Handler().Handle(
                Pedido(tipo: tipo, ambientes: ambientes.Split(','), dias: dias, motivo: new string('m', tamanhoDoMotivo)), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("excecao.corpo-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Failure);
            await _c.Repo.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("Campos ausentes no corpo: 422 excecao.corpo-invalido")]
        public async Task CamposAusentes()
        {
            var vazio = new PedirExcecaoCommand(AplicacaoPublicId, null, null, null, null, null, null, null, null);

            var r = await Handler().Handle(vazio, Ct);

            r.Errors[0].Code.Should().Be("excecao.corpo-invalido");
        }

        [Fact, DisplayName("Índice único do pedido pendente (corrida): 409 excecao.pedido-pendente-existe")]
        public async Task PedidoPendenteExiste()
        {
            _c.Uow.SaveChangesAsync().ThrowsAsync(new ViolacaoDeUnicidadeException("IX_Excecao_AplicacaoId_ChaveDoTipo"));

            var r = await Handler().Handle(Pedido(), Ct);

            r.Errors[0].Code.Should().Be("excecao.pedido-pendente-existe");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
        }

        [Fact, DisplayName("Outra violação de unicidade não é traduzida (segue como erro inesperado)")]
        public async Task OutraUnicidadeSobe()
        {
            _c.Uow.SaveChangesAsync().ThrowsAsync(new ViolacaoDeUnicidadeException("IX_Outro"));

            var chamada = () => Handler().Handle(Pedido(), Ct);

            await chamada.Should().ThrowAsync<ViolacaoDeUnicidadeException>();
        }

        [Fact, DisplayName("Renovar liga o pedido novo à Exceção ativa renovada, da mesma Aplicação")]
        public async Task Renovar()
        {
            var original = CenarioDeExcecao.Ativa();
            _c.Guarda(original);
            ExcecaoEntity? gravada = null;
            await _c.Repo.AdicionarAsync(Arg.Do<ExcecaoEntity>(e => gravada = e), Arg.Any<CancellationToken>());

            var r = await Handler().Handle(Pedido(renova: original.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            gravada!.RenovaId.Should().Be(original.Id);
            gravada.Estado.Should().Be(EstadoExcecao.Pendente);
            original.Estado.Should().Be(EstadoExcecao.Ativa);
        }

        [Fact, DisplayName("Renovar Exceção de lote, que só tem o Fluxo, não exige a Entrega do corpo")]
        public async Task RenovarSemAOrigemCompleta()
        {
            var original = CenarioDeExcecao.Ativa();
            _c.Guarda(original);
            var comando = new PedirExcecaoCommand(AplicacaoPublicId, null, Guid.NewGuid(), new AchadoDoPedido(original.ChaveDoTipo),
                "risco-aceito", ["qa"], Hoje.AddDays(30), Motivo20, original.PublicId);

            var r = await Handler().Handle(comando, Ct);

            r.Errors.Should().NotContain(e => e.Code == "excecao.corpo-invalido");
        }

        [Fact, DisplayName("Renovar Exceção pendente: 409 excecao.estado-invalido; inexistente: 404 excecao.nao-encontrada")]
        public async Task RenovarInvalida()
        {
            var pendente = CenarioDeExcecao.Pendente();
            _c.Guarda(pendente);

            var deUmaPendente = await Handler().Handle(Pedido(renova: pendente.PublicId), Ct);
            var inexistente = await Handler().Handle(Pedido(renova: Guid.NewGuid()), Ct);

            deUmaPendente.Errors[0].Code.Should().Be("excecao.estado-invalido");
            inexistente.Errors[0].Code.Should().Be("excecao.nao-encontrada");
        }

        [Fact, DisplayName("Renovar Exceção de outra Aplicação responde o mesmo 404")]
        public async Task RenovarDeOutraAplicacao()
        {
            var deOutra = CenarioDeExcecao.Ativa();
            typeof(ExcecaoEntity).GetProperty(nameof(ExcecaoEntity.AplicacaoId))!.SetValue(deOutra, 99L);
            _c.Guarda(deOutra);

            var r = await Handler().Handle(Pedido(renova: deOutra.PublicId), Ct);

            r.Errors[0].Code.Should().Be("excecao.nao-encontrada");
        }

        [Fact, DisplayName("Entrega e Fluxo do pedido são conferidos contra a Aplicação do registro")]
        public async Task Origem()
        {
            var entrega = Guid.NewGuid();
            var fluxo = Guid.NewGuid();
            _c.Query.ResolverOrigemAsync(entrega, fluxo, AplicacaoId, Arg.Any<CancellationToken>()).Returns(new OrigemDoPedido(11, 22));
            ExcecaoEntity? gravada = null;
            await _c.Repo.AdicionarAsync(Arg.Do<ExcecaoEntity>(e => gravada = e), Arg.Any<CancellationToken>());

            var ok = await Handler().Handle(Pedido(entrega: entrega, fluxo: fluxo), Ct);
            var deOutra = await Handler().Handle(Pedido(entrega: Guid.NewGuid(), fluxo: Guid.NewGuid()), Ct);

            ok.IsSuccess.Should().BeTrue();
            gravada!.EntregaId.Should().Be(11);
            gravada.FluxoId.Should().Be(22);
            deOutra.Errors[0].Code.Should().Be("excecao.corpo-invalido");
        }
    }
}
