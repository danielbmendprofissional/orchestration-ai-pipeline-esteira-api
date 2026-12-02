using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Data.Aplicacoes;
using Esteira.Data.Analises;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Data.Excecoes;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Excecoes
{
    // E2b.2 (spec 04-excecoes.md, "Reavaliar a Etapa" e "Concorrência" d): PostgreSQL real.
    [Trait("Fatia", "E2b")]
    public class ReavaliarEtapasPersistenciaTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long Pipeline = 777;
        private static readonly DateTime Agora = DateTime.UtcNow;
        private static readonly DateOnly Validade = DateOnly.FromDateTime(Agora).AddDays(20);

        private sealed class UsuarioDoTeste : IUsuarioAtual
        {
            public string Id => "sub-beto";
            public string Usuario => "beto";
            public string Nome => "Beto";
            public string Email => "b@x.com";
            public IReadOnlyList<string> Perfis => [];
            public bool EhMor => false;
        }

        private sealed class UnitOfWorkComBarreira(IUnitOfWork inner, Barrier barreira) : IUnitOfWork
        {
            public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
            public Task CommitAsync() => inner.CommitAsync();
            public Task RollbackAsync() => inner.RollbackAsync();
            public void DescartarRastreamento() => inner.DescartarRastreamento();
            public void Descartar(params object[] entidades) => inner.Descartar(entidades);
            private int _esperou;

            // Só na primeira gravação: fase 1 = os dois já leram a Etapa; fase 2 = o outro já gravou. A releitura depois do conflito não espera.
            public async Task<int> SaveChangesAsync()
            {
                if (Interlocked.Exchange(ref _esperou, 1) == 0)
                {
                    await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(30)));
                    await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(30)));
                }
                return await inner.SaveChangesAsync();
            }
        }

        // Etapa qa bloqueada por resultado.bloqueado, com a Análise de deploy (crítica + alta) e a decisão bloqueada gravadas.
        private async Task<CenarioDePipeline> CenarioBloqueadoAsync(string estadoCodigo = "resultado.bloqueado")
        {
            var c = await CenarioDePipeline.CriarAsync(infra);
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
            var etapa = fluxo.Etapa(EtapaDoFluxo.Qa);
            etapa.IniciarExecucao(Pipeline, Agora.AddMinutes(-20)).IsSuccess.Should().BeTrue();
            etapa.Bloquear(estadoCodigo, Agora.AddMinutes(-10)).IsSuccess.Should().BeTrue();

            var analise = AnaliseEntity.Criar(fluxo.Id, AmbienteDeploy.Qa, EscopoAnalise.Deploy, "k8s-a", "opengrep", TipoAnalise.Ferramenta,
                VereditoAnalise.Reprovado, null, Pipeline, Agora.AddMinutes(-10),
                [new NovoAchado(SeveridadeAchado.Critica, "t1", "r1", null, null, null), new NovoAchado(SeveridadeAchado.Alta, "t2", "r2", null, null, null)]).Value;
            var repo = new AnaliseRepositorio(ctx);
            await repo.SubstituirAsync(fluxo.Id, AmbienteDeploy.Qa, EscopoAnalise.Deploy, Pipeline, [analise], Ct);
            await repo.RegistrarDecisaoAsync(fluxo.Id, AmbienteDeploy.Qa, MomentoDoGate.Resultado,
                new AvaliacaoDoGate(DecisaoGate.Bloqueado, new ContagemDeSeveridade(1, 1, 0, 0), "resultado.bloqueado"), Pipeline, Agora.AddMinutes(-10), Ct);
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task AtivarExcecoesAsync(long aplicacaoId, params string[] chaves)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            foreach (var chave in chaves)
            {
                var e = ExcecaoEntity.Pedir(new NovoPedidoDeExcecao(aplicacaoId, chave, "titulo", "opengrep", "r", SeveridadeAchado.Alta,
                    TipoExcecao.RiscoAceito, [AmbienteDeploy.Qa], Validade, new string('m', 20), null, null, null), new("sub-ana", "Ana"), Agora).Value;
                ctx.Add(e);
                await ctx.SaveChangesAsync(Ct);
                e.Aprovar(new("sub-beto", "Beto"), false, null, Agora).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
        }

        private async Task<int> ReavaliarAsync(CenarioDePipeline c, Func<IUnitOfWork, IUnitOfWork>? uow = null)
        {
            await using var escrita = ContextoDoCadastro.Novo(infra);
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var unit = new UnitOfWork(escrita);
            var handler = new ReavaliarEtapasHandler(
                new ReavaliacaoRepositorio(escrita), new EntregaRepositorio(escrita), new AplicacaoRepositorio(escrita), new AnaliseRepositorio(escrita),
                new ExcecoesVigentesQuery(leitura, TimeProvider.System), uow?.Invoke(unit) ?? unit,
                new AuditoriaEf(escrita, new UsuarioDoTeste(), TimeProvider.System), TimeProvider.System);
            return await handler.ReavaliarAsync(c.Aplicacao.Id, [AmbienteDeploy.Qa], Ct);
        }

        private async Task<EtapaFluxoEntity> EtapaAsync(CenarioDePipeline c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await ctx.Set<EtapaFluxoEntity>().AsNoTracking().SingleAsync(e => e.FluxoId == c.Fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct);
        }

        [Fact, DisplayName("8: Exceções ativas cobrem tudo -> Etapa aguardando-aprovacao, decisão da pipeline regravada (liberado, contagem 0) e Auditoria Excecao gravada")]
        public async Task LiberaEGrava()
        {
            var c = await CenarioBloqueadoAsync();
            await AtivarExcecoesAsync(c.Aplicacao.Id, "opengrep:r1", "opengrep:r2");

            (await ReavaliarAsync(c)).Should().Be(1);

            var etapa = await EtapaAsync(c);
            (etapa.Estado, etapa.CodigoFalha).Should().Be((EstadoEtapa.AguardandoAprovacao, (string?)null));
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var decisao = await ctx.Set<DecisaoDoGateEntity>().AsNoTracking().SingleAsync(d => d.FluxoId == c.Fluxo.Id && d.Momento == MomentoDoGate.Resultado, Ct);
            (decisao.Decisao, decisao.Critica, decisao.Alta, decisao.PipelineGitLabId).Should().Be((DecisaoGate.Liberado, 0, 0, Pipeline));
            var audit = await ctx.Set<RegistroAuditoriaEntity>().AsNoTracking().Where(a => a.AplicacaoId == c.Aplicacao.Id).ToListAsync(Ct);
            var registro = audit.Should().ContainSingle().Which;
            (registro.Categoria, registro.Entidade, registro.EntidadePublicId).Should().Be((CategoriaAuditoria.Excecao, "EtapaFluxo", etapa.PublicId));
            registro.Antes.Should().Contain("bloqueada");
            registro.Depois.Should().Contain("aguardando-aprovacao");
        }

        [Fact, DisplayName("8: Exceção cobre só parte -> Etapa segue bloqueada e nada é gravado")]
        public async Task ParcialNaoLibera()
        {
            var c = await CenarioBloqueadoAsync();
            await AtivarExcecoesAsync(c.Aplicacao.Id, "opengrep:r1");

            (await ReavaliarAsync(c)).Should().Be(0);

            (await EtapaAsync(c)).Estado.Should().Be(EstadoEtapa.Bloqueada);
            await using var ctx = ContextoDoCadastro.Novo(infra);
            (await ctx.Set<DecisaoDoGateEntity>().AsNoTracking().SingleAsync(d => d.FluxoId == c.Fluxo.Id, Ct)).Decisao.Should().Be(DecisaoGate.Bloqueado);
        }

        [Fact, DisplayName("8: Etapa bloqueada por gate.bloqueado nunca é listada nem mexida")]
        public async Task GateBloqueadoNaoMexe()
        {
            var c = await CenarioBloqueadoAsync("gate.bloqueado");
            await AtivarExcecoesAsync(c.Aplicacao.Id, "opengrep:r1", "opengrep:r2");

            (await ReavaliarAsync(c)).Should().Be(0);

            var etapa = await EtapaAsync(c);
            (etapa.Estado, etapa.CodigoFalha).Should().Be((EstadoEtapa.Bloqueada, "gate.bloqueado"));
        }

        [Fact, DisplayName("12: Desbloquear contra um gate novo (barreira): o gate novo grava primeiro, o Desbloquear relê, recua, sem erro, e a Etapa fica bloqueada por gate.bloqueado")]
        public async Task CorridaDesbloquearContraGateNovo()
        {
            var c = await CenarioBloqueadoAsync();
            await AtivarExcecoesAsync(c.Aplicacao.Id, "opengrep:r1", "opengrep:r2");
            using var barreira = new Barrier(2);

            // O gate novo (reexecução + bloqueio) grava e só então libera a barreira em que o Desbloquear espera para gravar.
            async Task GateNovoAsync()
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo.PublicId, Ct))!;
                var etapa = fluxo.Etapa(EtapaDoFluxo.Qa);
                etapa.IniciarExecucao(Pipeline + 1, Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
                etapa.Bloquear("gate.bloqueado", Agora.AddMinutes(2)).IsSuccess.Should().BeTrue();
                // Fase 1: espera o Desbloquear ter lido a Etapa antiga; grava antes dele; fase 2: libera o Desbloquear para gravar.
                await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(30)), Ct);
                await ctx.SaveChangesAsync(Ct);
                await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(30)), Ct);
            }

            var reavaliar = ReavaliarAsync(c, u => new UnitOfWorkComBarreira(u, barreira));
            var gate = GateNovoAsync();
            await Task.WhenAll(reavaliar, gate);

            (await reavaliar).Should().Be(0);
            var etapa = await EtapaAsync(c);
            (etapa.Estado, etapa.CodigoFalha, etapa.PipelineGitLabId).Should().Be((EstadoEtapa.Bloqueada, "gate.bloqueado", Pipeline + 1));
        }
    }
}
