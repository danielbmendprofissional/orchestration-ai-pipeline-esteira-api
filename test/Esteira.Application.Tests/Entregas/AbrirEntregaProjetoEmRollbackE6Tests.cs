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
    // E6.5 (critério 14): com o Projeto em rollback a Esteira recusa abrir Entrega que o toque (409 entrega.projeto-em-rollback).
    [Trait("Fatia", "E6")]
    public class AbrirEntregaProjetoEmRollbackE6Tests
    {
        private const long AplicacaoId = 7;
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";

        private sealed class FakeRelogio(DateTime agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(agora, TimeSpan.Zero);
        }

        private static T DefinirId<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private async Task<(Result<Guid> Resultado, List<EntregaEntity> Gravadas)> Abrir(bool emRollback, bool e6Ligada = true)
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
            opcoes.E6Ligada.Returns(e6Ligada);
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
            if (emRollback)
                rollbacks.ObterAbertoDoProjetoAsync(10, Arg.Any<CancellationToken>())
                    .Returns(RollbackDoProjetoEntity.Pedir(10, 20, 30, 31, Sha, "motivo do rollback", "sub-9", "Beltrano", T0).Value);
            var gravadas = new List<EntregaEntity>();
            await entregas.AdicionarAsync(Arg.Do<EntregaEntity>(e => gravadas.Add(e)), Arg.Any<CancellationToken>());
            var handler = new AbrirEntregaHandler(acesso, autorizacao, aplicacoes, projetos, pessoas, entregas, usuario, Substitute.For<IAuditoria>(), new FakeRelogio(T0),
                orquestracao: opcoes, rollbacks: rollbacks);

            var r = await handler.Handle(new AbrirEntregaCommand(publicId,
                [new FluxoParaAbrir(projeto.PublicId, TipoMudanca.Minor, [new FatiaParaAbrir("B2", true)])]), TestContext.Current.CancellationToken);
            return (r, gravadas);
        }

        [Fact, DisplayName("14: Projeto em rollback recusa abrir Entrega: 409 entrega.projeto-em-rollback, nada gravado")]
        public async Task Recusa()
        {
            var (r, gravadas) = await Abrir(emRollback: true);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("entrega.projeto-em-rollback", TipoErro.Conflict));
            gravadas.Should().BeEmpty();
        }

        [Fact, DisplayName("14: Projeto sem rollback aberto abre a Entrega normalmente")]
        public async Task AbreSemRollback()
        {
            var (r, gravadas) = await Abrir(emRollback: false);

            r.IsSuccess.Should().BeTrue();
            gravadas.Should().ContainSingle();
        }

        [Fact, DisplayName("19: sem Features:E6 a trava não existe (a Esteira se comporta como na E7)")]
        public async Task SemE6NaoTrava()
        {
            var (r, _) = await Abrir(emRollback: true, e6Ligada: false);

            r.IsSuccess.Should().BeTrue();
        }
    }
}
