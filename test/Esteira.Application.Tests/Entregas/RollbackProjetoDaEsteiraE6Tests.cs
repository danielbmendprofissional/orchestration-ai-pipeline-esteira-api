using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.5 (critério 19): o Projeto da própria Esteira (ESTEIRA_FALLBACK) não recebe Ação de rollback (ADR-0025: fora do esquema de Entrega/Fluxo).
    [Trait("Fatia", "E6")]
    public class RollbackProjetoDaEsteiraE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ApiId = 10, WebId = 11;
        private const string Motivo = "a versão publicada quebrou o checkout";
        private const string MotivoContract = "o MOR confirma que a migration é compatível";
        private static readonly ContextoDoRollback Publicador = new(AppId, PessoaId, "sub-pub", "Publicadora", false);
        private static readonly ContextoDoRollback Mor = new(AppId, PessoaId, "sub-mor", "Mor", true);

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddHours(1), TimeSpan.Zero);
        }

        private sealed class Rollbacks : IRollbackRepositorio
        {
            public List<RollbackDoProjetoEntity> Linhas { get; } = [];
            public List<FluxoEntity> Fluxos { get; } = [];

            public Task AdicionarAsync(RollbackDoProjetoEntity rollback, CancellationToken cancellationToken = default)
            {
                typeof(EntityBase).GetProperty(nameof(EntityBase.Id))!.SetValue(rollback, 500L + Linhas.Count);
                Linhas.Add(rollback);
                return Task.CompletedTask;
            }

            public Task<RollbackDoProjetoEntity?> ObterAbertoDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default)
                => Task.FromResult(Linhas.FirstOrDefault(r => r.ProjetoId == projetoId && r.Aberto));

            public Task<IReadOnlyList<FluxoEntity>> ListarFluxosDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<FluxoEntity>>(Fluxos.Where(f => f.ProjetoId == projetoId).ToList());
        }

        private readonly Rollbacks _rollbacks = new();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly List<AcaoBotEntity> _pedidas = [];
        private readonly Dictionary<string, LiberacaoDaFatiaEntity> _liberacaoDe = [];
        private readonly Dictionary<(long, string), FlagDoAmbienteEntity> _flagDe = [];
        private readonly List<DependenciaProjetoEntity> _dependencias = [];
        private readonly ProjetoEntity _api = Id(ProjetoEntity.Criar(AppId, 101, "grupo/esteira-api", "esteira-api", Stack.Dotnet), ApiId);
        private readonly ProjetoEntity _web = Id(ProjetoEntity.Criar(AppId, 102, "grupo/web", "web", Stack.Angular), WebId);
        private readonly PessoaEntity _pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
        private int _saves;

        public RollbackProjetoDaEsteiraE6Tests()
        {
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<ProjetoEntity>>([_api, _web]));
            _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<DependenciaProjetoEntity>>(_dependencias));
            _liberacoes.ObterAsync(AppId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _liberacaoDe.GetValueOrDefault(c.ArgAt<string>(1)));
            _liberacoes.ObterFlagAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => _flagDe.GetValueOrDefault((c.ArgAt<long>(0), c.ArgAt<string>(1))));
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a =>
            {
                typeof(EntityBase).GetProperty(nameof(EntityBase.Id))!.SetValue(a, 900L + _pedidas.Count);
                _pedidas.Add(a);
            }), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _uow.SaveChangesAsync().Returns(_ => Task.FromResult(++_saves));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private RollbackDeProducao Servico()
            => new(_rollbacks, _liberacoes, _projetos, _acoes, _uow, _auditoria, _publicador, new Relogio());

        private static string Sha(char c) => new(c, 40);

        private static void Prd(FluxoEntity f, string status)
        {
            var etapa = f.Etapa(EtapaDoFluxo.Prd);
            etapa.IniciarExecucao(1, T0.AddMinutes(1));
            etapa.AplicarStatusDaPipeline(status, T0.AddMinutes(2));
        }

        // Fluxo anterior do Projeto, já publicado (o alvo do rollback), numa Entrega própria.
        private FluxoEntity Publicado(ProjetoEntity projeto, long id, char sha, string codigo = "A1", bool contract = false)
        {
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega(codigo, true, contract)])], T0).Value, id + 1000);
            var fluxo = Id(entrega.Fluxos[0], id);
            fluxo.RegistrarSha(Sha(sha));
            Prd(fluxo, "success");
            _rollbacks.Fluxos.Add(fluxo);
            return fluxo;
        }


        [Fact, DisplayName("19: pedir Rollback de Fluxo do Projeto da própria Esteira é recusado (409 rollback.projeto-da-esteira): nada gravado, nenhuma Ação")]
        public async Task ProjetoDaEsteiraNaoRecebeAcao()
        {
            Publicado(_api, 20, 'a');
            var atual = Publicado(_api, 30, 'c');

            var r = await Servico().PedirAsync(Publicador, atual, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.projeto-da-esteira", TipoErro.Conflict));
            _pedidas.Should().BeEmpty();
            _rollbacks.Linhas.Should().BeEmpty();
            atual.Revertido.Should().BeFalse();
        }
    }
}
