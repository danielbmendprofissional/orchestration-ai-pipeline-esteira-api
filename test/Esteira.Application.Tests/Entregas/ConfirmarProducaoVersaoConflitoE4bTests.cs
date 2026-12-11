using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Esteira.Application.Tests.Entregas
{
    // E4b.2: a violação do índice único (ProjetoId, Versao) na confirmação da produção é a corrida perdida: 409 pipeline.conflito-de-gravacao.
    [Trait("Fatia", "E4b")]
    public class ConfirmarProducaoVersaoConflitoE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static async Task<Result<EtapaDecididaDto>> Confirmar(string restricao)
        {
            var entregas = Substitute.For<IEntregaRepositorio>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            var pessoas = Substitute.For<IPessoaRepositorio>();
            var uow = Substitute.For<IUnitOfWork>();
            var usuario = Substitute.For<IUsuarioAtual>();
            var orquestrador = Substitute.For<IOrquestradorDoFluxo>();

            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            var fluxo = Id(entrega.Fluxos[0], 30);
            foreach (var e in new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml })
            {
                var etapa = fluxo.Etapa(e);
                etapa.IniciarExecucao(1, T0.AddMinutes(1));
                etapa.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
                etapa.Aprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), 3, false, null, T0.AddMinutes(3));
            }
            fluxo.AplicarAprovacao(T0.AddMinutes(4));

            entregas.ObterPorPublicIdAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(entrega);
            acesso.ObterPublicIdAsync(7, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            usuario.Id.Returns("sub-bia");
            usuario.Nome.Returns("Fulana");
            usuario.EhMor.Returns(false);
            pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), 4));
            autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Publicador]));
            orquestrador.Ativo.Returns(true);
            orquestrador.AoConfirmarProducaoAsync(Arg.Any<ContextoDaOrquestracao>(), Arg.Any<FluxoEntity>(), Arg.Any<CancellationToken>())
                .Returns(Result.Sucesso());
            uow.SaveChangesAsync().Throws(new ViolacaoDeUnicidadeException(restricao));

            var decisor = new DecidirEtapaHandler(entregas, autorizacao, acesso, pessoas, uow, Substitute.For<IAuditoria>(), usuario,
                new RelogioFixo(T0.AddHours(1)), Substitute.For<IPublicadorDeEventos>(), orquestrador: orquestrador);
            var r = await decisor.Handle(new ConfirmarProducaoCommand(entrega.PublicId, fluxo.PublicId, null), Ct);
            await uow.Received(1).RollbackAsync();
            return r;
        }

        [Fact, DisplayName("2: violação do índice único de versão ao confirmar a produção vira 409 pipeline.conflito-de-gravacao")]
        public async Task ViolacaoDoIndiceDeVersao()
        {
            var r = await Confirmar("IX_Fluxo_ProjetoId_Versao");

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("pipeline.conflito-de-gravacao");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
        }

        [Fact, DisplayName("2: outra violação de unicidade (ocupação) segue como aprovacao.estado-invalido")]
        public async Task OutraViolacaoSegueComoAntes()
        {
            var r = await Confirmar("IX_OcupacaoAmbiente_ProjetoId_Ambiente");

            r.Errors[0].Code.Should().Be("aprovacao.estado-invalido");
        }
    }
}
