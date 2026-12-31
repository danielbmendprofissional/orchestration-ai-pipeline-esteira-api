using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Excecoes;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Esteira.Application.Tests.Excecoes.CenarioDeExcecao;

namespace Esteira.Application.Tests.Excecoes
{
    // E2b.3, critérios 12 e 15 (+ papéis de decidir da spec 04-excecoes.md): portas substituídas.
    [Trait("Fatia", "E2b")]
    public class DecidirExcecaoTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly CenarioDeExcecao _c = new();

        private DecidirExcecaoHandler Handler()
            => new(_c.Repo, _c.Query, _c.Autorizacao, _c.Uow, _c.Auditoria, _c.Usuario, _c.Relogio, _c.Reavaliador);

        [Fact, DisplayName("Aprovador técnico aprova pedido de outra pessoa: ativa, Auditoria e depois do commit reavalia as Etapas nos Ambientes dela")]
        public async Task AprovadorAprova()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Pendente(ambientes: [AmbienteDeploy.Qa, AmbienteDeploy.Hml]);
            _c.Guarda(e);
            var ordem = new List<string>();
            _c.Uow.SaveChangesAsync().Returns(_ => { ordem.Add("commit"); return Task.FromResult(1); });
            _c.Reavaliador.ReavaliarAsync(AplicacaoId, Arg.Any<IReadOnlyCollection<AmbienteDeploy>>(), Arg.Any<CancellationToken>())
                .Returns(_ => { ordem.Add("reavaliar"); return Task.FromResult(0); });

            var r = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, null), Ct);

            r.IsSuccess.Should().BeTrue();
            e.Estado.Should().Be(EstadoExcecao.Ativa);
            e.DecididaPorSub.Should().Be("sub-chefe");
            ordem.Should().Equal("commit", "reavaliar");
            await _c.Reavaliador.Received(1).ReavaliarAsync(AplicacaoId,
                Arg.Is<IReadOnlyCollection<AmbienteDeploy>>(a => a.SequenceEqual(new[] { AmbienteDeploy.Qa, AmbienteDeploy.Hml })), Arg.Any<CancellationToken>());
            _c.Auditoria.Received(1).Registrar("Excecao", e.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Excecao && d.AplicacaoId == AplicacaoId && !d.Autoaprovacao));
        }

        [Fact, DisplayName("Falha do reavaliador depois do commit nunca desfaz nem derruba a decisão")]
        public async Task ReavaliadorQuebra()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Pendente();
            _c.Guarda(e);
            _c.Reavaliador.ReavaliarAsync(default, default!, default).ThrowsForAnyArgs(new InvalidOperationException("falha"));

            var r = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, null), Ct);

            r.IsSuccess.Should().BeTrue();
            e.Estado.Should().Be(EstadoExcecao.Ativa);
        }

        [Theory, DisplayName("Quem não é Aprovador técnico nem MOR: 403 excecao.sem-permissao, nada gravado")]
        [InlineData(PapelAplicacao.Membro)]
        [InlineData(PapelAplicacao.Analista)]
        [InlineData(PapelAplicacao.AprovadorNegocio)]
        [InlineData(PapelAplicacao.Publicador)]
        public async Task SemPermissaoParaDecidir(PapelAplicacao papel)
        {
            _c.Entrar("sub-x", "X", false, papel);
            var e = CenarioDeExcecao.Pendente();
            _c.Guarda(e);

            var aprovar = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, null), Ct);
            var reprovar = await Handler().Handle(new ReprovarExcecaoCommand(e.PublicId, Motivo10), Ct);

            foreach (var r in new[] { aprovar, reprovar })
            {
                r.Errors[0].Code.Should().Be("excecao.sem-permissao");
                r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
            }
            e.Estado.Should().Be(EstadoExcecao.Pendente);
            await _c.Uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("Sem papel na Aplicação do registro e Exceção inexistente respondem o mesmo 404 excecao.nao-encontrada")]
        public async Task NaoEncontradaUniforme()
        {
            _c.Entrar("sub-x", "X", false);
            var e = CenarioDeExcecao.Pendente();
            _c.Guarda(e);

            var semAcesso = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, null), Ct);
            var inexistente = await Handler().Handle(new AprovarExcecaoCommand(Guid.NewGuid(), null), Ct);

            foreach (var r in new[] { semAcesso, inexistente })
            {
                r.Errors[0].Code.Should().Be("excecao.nao-encontrada");
                r.Errors[0].Type.Should().Be(TipoErro.NotFound);
            }
        }

        [Fact, DisplayName("Quem pediu e é Aprovador técnico (não MOR) não aprova a própria: 403 excecao.autoaprovacao-nao-permitida")]
        public async Task AutoaprovacaoNegada()
        {
            _c.Entrar("sub-ana", "Ana", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Pendente("sub-ana");
            _c.Guarda(e);

            var r = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, Motivo10), Ct);

            r.Errors[0].Code.Should().Be("excecao.autoaprovacao-nao-permitida");
            r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
            e.Estado.Should().Be(EstadoExcecao.Pendente);
        }

        [Fact, DisplayName("MOR aprova a própria com motivo: ativa marcada como autoaprovação e a Auditoria leva a marca")]
        public async Task MorAutoaprova()
        {
            _c.Entrar("sub-ana", "Ana", true);
            var e = CenarioDeExcecao.Pendente("sub-ana");
            _c.Guarda(e);

            var r = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, Motivo10), Ct);

            r.IsSuccess.Should().BeTrue();
            e.Autoaprovacao.Should().BeTrue();
            _c.Auditoria.Received(1).Registrar("Excecao", e.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Autoaprovacao && d.Motivo == Motivo10));
        }

        [Fact, DisplayName("MOR autoaprovando sem motivo: 422 excecao.corpo-invalido")]
        public async Task MorAutoaprovaSemMotivo()
        {
            _c.Entrar("sub-ana", "Ana", true);
            var e = CenarioDeExcecao.Pendente("sub-ana");
            _c.Guarda(e);

            var r = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, null), Ct);

            r.Errors[0].Code.Should().Be("excecao.corpo-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Failure);
        }

        [Fact, DisplayName("Reprovar com motivo: reprovada e Auditoria com o motivo; não reavalia Etapa")]
        public async Task Reprova()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Pendente();
            _c.Guarda(e);

            var r = await Handler().Handle(new ReprovarExcecaoCommand(e.PublicId, Motivo10), Ct);

            r.IsSuccess.Should().BeTrue();
            e.Estado.Should().Be(EstadoExcecao.Reprovada);
            _c.Auditoria.Received(1).Registrar("Excecao", e.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Excecao && d.Motivo == Motivo10));
            await _c.Reavaliador.DidNotReceiveWithAnyArgs().ReavaliarAsync(default, default!, default);
        }

        [Fact, DisplayName("Reprovar sem motivo: 422 excecao.corpo-invalido, nada gravado")]
        public async Task ReprovaSemMotivo()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Pendente();
            _c.Guarda(e);

            var r = await Handler().Handle(new ReprovarExcecaoCommand(e.PublicId, "curto"), Ct);

            r.Errors[0].Code.Should().Be("excecao.corpo-invalido");
            await _c.Uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("Revogar Exceção ativa: revogada, Auditoria, e nunca reavalia Etapa (revogar não rebloqueia sozinho)")]
        public async Task Revoga()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Ativa();
            _c.Guarda(e);

            var r = await Handler().Handle(new RevogarExcecaoCommand(e.PublicId, Motivo10), Ct);

            r.IsSuccess.Should().BeTrue();
            e.Estado.Should().Be(EstadoExcecao.Revogada);
            _c.Auditoria.Received(1).Registrar("Excecao", e.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Excecao && d.Motivo == Motivo10));
            await _c.Reavaliador.DidNotReceiveWithAnyArgs().ReavaliarAsync(default, default!, default);
        }

        [Fact, DisplayName("Revogar o que não está ativa: 409 excecao.estado-invalido")]
        public async Task RevogaPendente()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Pendente();
            _c.Guarda(e);

            var r = await Handler().Handle(new RevogarExcecaoCommand(e.PublicId, Motivo10), Ct);

            r.Errors[0].Code.Should().Be("excecao.estado-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
        }

        [Fact, DisplayName("Excluir: vale para qualquer estado, fica excluida, vai para a Auditoria e não reavalia Etapa; excluir de novo é 409")]
        public async Task Exclui()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Pendente();
            _c.Guarda(e);

            var r = await Handler().Handle(new ExcluirExcecaoCommand(e.PublicId, Motivo10), Ct);
            var deNovo = await Handler().Handle(new ExcluirExcecaoCommand(e.PublicId, Motivo10), Ct);

            r.IsSuccess.Should().BeTrue();
            e.Estado.Should().Be(EstadoExcecao.Excluida);
            deNovo.Errors[0].Code.Should().Be("excecao.estado-invalido");
            _c.Auditoria.Received(1).Registrar("Excecao", e.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Excecao && d.Motivo == Motivo10));
            await _c.Reavaliador.DidNotReceiveWithAnyArgs().ReavaliarAsync(default, default!, default);
        }

        [Fact, DisplayName("Excluir sem motivo ou sem o papel: recusado, nada gravado")]
        public async Task ExcluiRecusado()
        {
            var e = CenarioDeExcecao.Ativa();
            _c.Guarda(e);
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var semMotivo = await Handler().Handle(new ExcluirExcecaoCommand(e.PublicId, "curto"), Ct);
            _c.Entrar("sub-ana", "Ana", false, PapelAplicacao.Membro);
            var semPapel = await Handler().Handle(new ExcluirExcecaoCommand(e.PublicId, Motivo10), Ct);

            semMotivo.Errors[0].Code.Should().Be("excecao.corpo-invalido");
            semPapel.Errors[0].Code.Should().Be("excecao.sem-permissao");
            e.Estado.Should().Be(EstadoExcecao.Ativa);
            await _c.Uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("Cancelar: só quem pediu, enquanto pendente; Auditoria registrada")]
        public async Task CancelaQuemPediu()
        {
            _c.Entrar("sub-ana", "Ana", false, PapelAplicacao.Membro);
            var e = CenarioDeExcecao.Pendente("sub-ana");
            _c.Guarda(e);

            var r = await Handler().Handle(new CancelarExcecaoCommand(e.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            e.Estado.Should().Be(EstadoExcecao.Cancelada);
            _c.Auditoria.Received(1).Registrar("Excecao", e.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Excecao));
        }

        [Fact, DisplayName("Cancelar pedido de outra pessoa (mesmo MOR ou Aprovador técnico): 403 excecao.sem-permissao")]
        public async Task CancelaOutraPessoa()
        {
            _c.Entrar("sub-chefe", "Chefe", true);
            var e = CenarioDeExcecao.Pendente("sub-ana");
            _c.Guarda(e);

            var r = await Handler().Handle(new CancelarExcecaoCommand(e.PublicId), Ct);

            r.Errors[0].Code.Should().Be("excecao.sem-permissao");
            e.Estado.Should().Be(EstadoExcecao.Pendente);
        }

        [Fact, DisplayName("12: decisão que perde a corrida (xmin) devolve 409 excecao.estado-invalido, nunca exceção")]
        public async Task PerdeACorrida()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Pendente();
            _c.Guarda(e);
            _c.Uow.SaveChangesAsync().ThrowsAsync(new ConcorrenciaOtimistaException());

            var r = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, null), Ct);

            r.Errors[0].Code.Should().Be("excecao.estado-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            await _c.Reavaliador.DidNotReceiveWithAnyArgs().ReavaliarAsync(default, default!, default);
        }

        [Fact, DisplayName("Aprovar o que já foi decidido: 409 excecao.estado-invalido")]
        public async Task JaDecidida()
        {
            _c.Entrar("sub-chefe", "Chefe", false, PapelAplicacao.AprovadorTecnico);
            var e = CenarioDeExcecao.Ativa();
            _c.Guarda(e);

            var r = await Handler().Handle(new AprovarExcecaoCommand(e.PublicId, null), Ct);

            r.Errors[0].Code.Should().Be("excecao.estado-invalido");
        }
    }
}
