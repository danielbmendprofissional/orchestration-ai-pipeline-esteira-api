using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // Rollback concluído não trava: a Entrega abre com a confirmação de que a causa foi corrigida, e a confirmação vai para a Auditoria.
    [Trait("Fatia", "E6")]
    public class AbrirEntregaDepoisDoRollbackTests
    {
        private const long AplicacaoId = 7;
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0, TimeSpan.Zero);
        }

        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly List<EntregaEntity> _gravadas = [];

        private static T DefinirId<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private async Task<Result<Guid>> Abrir(bool confirmado)
        {
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            var aplicacoes = Substitute.For<IAplicacaoRepositorio>();
            var projetos = Substitute.For<IProjetoRepositorio>();
            var pessoas = Substitute.For<IPessoaRepositorio>();
            var entregas = Substitute.For<IEntregaRepositorio>();
            var usuario = Substitute.For<IUsuarioAtual>();
            var rollbacks = Substitute.For<IRollbackRepositorio>();
            var opcoes = Substitute.For<IOpcoesDaOrquestracao>();
            opcoes.E6Ligada.Returns(true);
            var publicId = Guid.NewGuid();
            var projeto = DefinirId(ProjetoEntity.Criar(AplicacaoId, 110, "g/p", "p", Stack.Dotnet), 10);
            usuario.Id.Returns("sub-1");
            acesso.ResolverIdAsync(publicId, Arg.Any<CancellationToken>()).Returns(AplicacaoId);
            autorizacao.ObterAcessoAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            aplicacoes.ObterAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(DefinirId(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AplicacaoId));
            pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>()).Returns(DefinirId(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3));
            projetos.ObterPorPublicIdAsync(projeto.PublicId, Arg.Any<CancellationToken>()).Returns(projeto);
            projetos.ObterAmbienteAsync(projeto.Id, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(projeto.Id, AmbienteDeploy.Qa, true).Value);
            var concluido = RollbackDoProjetoEntity.Pedir(10, 20, 30, 31, Sha, "motivo do rollback", "sub-9", "Beltrano", T0).Value;
            concluido.Iniciar(T0);
            concluido.Concluir(T0);
            rollbacks.ObterAbertoDoProjetoAsync(10, Arg.Any<CancellationToken>()).Returns(concluido);
            await entregas.AdicionarAsync(Arg.Do<EntregaEntity>(e => _gravadas.Add(e)), Arg.Any<CancellationToken>());
            var handler = new AbrirEntregaHandler(acesso, autorizacao, aplicacoes, projetos, pessoas, entregas, usuario, _auditoria, new Relogio(),
                orquestracao: opcoes, rollbacks: rollbacks);

            return await handler.Handle(new AbrirEntregaCommand(publicId,
                [new FluxoParaAbrir(projeto.PublicId, TipoMudanca.Minor, [new FatiaParaAbrir("B2", true)])],
                RollbackConfirmado: confirmado), TestContext.Current.CancellationToken);
        }

        [Fact, DisplayName("Rollback concluído sem confirmação: 409 entrega.rollback-sem-confirmacao, nada gravado")]
        public async Task SemConfirmacao()
        {
            var r = await Abrir(confirmado: false);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("entrega.rollback-sem-confirmacao", TipoErro.Conflict));
            _gravadas.Should().BeEmpty();
        }

        [Fact, DisplayName("Rollback concluído com confirmação: abre e registra a confirmação na Auditoria")]
        public async Task ComConfirmacao()
        {
            var r = await Abrir(confirmado: true);

            r.IsSuccess.Should().BeTrue();
            _gravadas.Should().ContainSingle();
            _auditoria.ReceivedCalls().Count().Should().Be(2, "a abertura e a confirmação");
        }
    }
}
