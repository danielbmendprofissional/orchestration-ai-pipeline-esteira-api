using System.Reflection;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Excecoes;
using NSubstitute;

namespace Esteira.Application.Tests.Excecoes
{
    // Peças comuns dos testes de Application da E2b.3 (portas substituídas, relógio fixo).
    internal sealed class RelogioFixo(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    internal sealed class CenarioDeExcecao
    {
        public const long AplicacaoId = 7;
        public static readonly Guid AplicacaoPublicId = Guid.NewGuid();
        public static readonly DateTime Agora = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        public static readonly DateOnly Hoje = new(2026, 11, 29);
        public static readonly string Motivo20 = new('m', 20);
        public static readonly string Motivo10 = new('d', 10);

        public readonly IExcecaoRepositorio Repo = Substitute.For<IExcecaoRepositorio>();
        public readonly IExcecaoQuery Query = Substitute.For<IExcecaoQuery>();
        public readonly IAutorizacaoAplicacao Autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        public readonly IAcessoAplicacaoQuery Acesso = Substitute.For<IAcessoAplicacaoQuery>();
        public readonly IUnitOfWork Uow = Substitute.For<IUnitOfWork>();
        public readonly IAuditoria Auditoria = Substitute.For<IAuditoria>();
        public readonly IUsuarioAtual Usuario = Substitute.For<IUsuarioAtual>();
        public readonly IReavaliadorDeEtapas Reavaliador = Substitute.For<IReavaliadorDeEtapas>();
        public readonly TimeProvider Relogio = new RelogioFixo(Agora);

        public CenarioDeExcecao(string sub = "sub-bia", string nome = "Bia", bool mor = false, params PapelAplicacao[] papeis)
        {
            Entrar(sub, nome, mor, papeis);
            Acesso.ResolverIdAsync(AplicacaoPublicId, Arg.Any<CancellationToken>()).Returns(AplicacaoId);
            Query.ObterAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                .Returns(ci => new ExcecaoDetalheDto { Id = ci.Arg<Guid>(), Estado = "pendente" });
            Query.ObterAchadoConhecidoAsync(AplicacaoId, "opengrep:csharp.sqli", Arg.Any<CancellationToken>())
                .Returns(new AchadoConhecido("SQL injection", "opengrep", "csharp.sqli", SeveridadeAchado.Alta));
        }

        public void Entrar(string sub, string nome, bool mor, params PapelAplicacao[] papeis)
        {
            Usuario.Id.Returns(sub);
            Usuario.Nome.Returns(nome);
            Usuario.EhMor.Returns(mor);
            var acesso = new AcessoAplicacao(mor, papeis);
            Autorizacao.ObterAcessoAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(acesso);
            Autorizacao.AutorizarAsync(AplicacaoId, Arg.Any<OperacaoAplicacao>(), Arg.Any<CancellationToken>()).Returns(ci =>
                !acesso.EhMor && !acesso.TemPapel ? Esteira.Domain.Common.Resultados.Result.Falha(AutorizacaoAplicacao.NaoEncontrada)
                : acesso.Pode(ci.Arg<OperacaoAplicacao>()) ? Esteira.Domain.Common.Resultados.Result.Sucesso()
                : Esteira.Domain.Common.Resultados.Result.Falha(AutorizacaoAplicacao.PapelInsuficiente));
        }

        public static PedirExcecaoCommand Pedido(
            string chave = "opengrep:csharp.sqli", string tipo = "risco-aceito", string[]? ambientes = null, int dias = 30,
            string? motivo = null, Guid? renova = null, Guid? entrega = null, Guid? fluxo = null)
            => new(AplicacaoPublicId, entrega, fluxo, new AchadoDoPedido(chave), tipo, ambientes ?? ["qa"], Hoje.AddDays(dias), motivo ?? Motivo20, renova);

        // Exceção no estado pedido, como o repositório a devolveria (Id e PublicId atribuídos).
        public static ExcecaoEntity Pendente(string pedidaPorSub = "sub-ana", IReadOnlyList<AmbienteDeploy>? ambientes = null, long id = 55)
        {
            var e = ExcecaoEntity.Pedir(
                new NovoPedidoDeExcecao(AplicacaoId, "opengrep:csharp.sqli", "SQL injection", "opengrep", "csharp.sqli", SeveridadeAchado.Alta,
                    TipoExcecao.RiscoAceito, ambientes ?? [AmbienteDeploy.Qa], Hoje.AddDays(30), Motivo20, null, null, null),
                new PessoaDaExcecao(pedidaPorSub, "Ana"), Agora.AddDays(-1)).Value;
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        public static ExcecaoEntity Ativa(string pedidaPorSub = "sub-ana", IReadOnlyList<AmbienteDeploy>? ambientes = null)
        {
            var e = Pendente(pedidaPorSub, ambientes);
            e.Aprovar(new PessoaDaExcecao("sub-chefe", "Chefe"), false, null, Agora.AddHours(-1)).IsSuccess.Should_BeTrue();
            return e;
        }

        public void Guarda(ExcecaoEntity e)
            => Repo.ObterAsync(e.PublicId, Arg.Any<CancellationToken>()).Returns(e);
    }

    internal static class AfirmacaoSimples
    {
        public static void Should_BeTrue(this bool valor)
        {
            if (!valor)
                throw new InvalidOperationException("Pré-condição do cenário de teste não se cumpriu.");
        }
    }
}
