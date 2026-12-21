using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E8.2 (critérios 1, 5 e 6): IControleDeFlags.ExcluirProntaAsync grava a FatiaExcluida e audita, sem tocar em FlagDoAmbiente.
    [Trait("Fatia", "E8")]
    public class ExcluirProntaControleE8Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0);
        }

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IFatiaExcluidaRepositorio _exclusoes = Substitute.For<IFatiaExcluidaRepositorio>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly List<FatiaExcluidaEntity> _adicionadas = [];

        public ExcluirProntaControleE8Tests()
            => _exclusoes.When(e => e.AdicionarAsync(Arg.Any<FatiaExcluidaEntity>(), Arg.Any<CancellationToken>()))
                .Do(c => _adicionadas.Add(c.Arg<FatiaExcluidaEntity>()));

        private Task<Result> Excluir(string codigo = " b3 ", bool semFlag = true, string? motivo = "Fatia substituída por outra abordagem")
            => new ControleDeFlags(Substitute.For<IOpcoesDaOrquestracao>(), _liberacoes, new RelogioFixo(),
                    uow: Substitute.For<IUnitOfWork>(), auditoria: _auditoria, exclusoes: _exclusoes)
                .ExcluirProntaAsync(codigo, semFlag, motivo, new ContextoDaLiberacao(AppId, 3, "sub-9", "Beto", false), Ct);

        [Theory, DisplayName("1: grava a FatiaExcluida com motivo, nome, data e SemFlag, audita e não toca em FlagDoAmbiente")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Grava(bool semFlag)
        {
            var r = await Excluir(semFlag: semFlag);

            r.IsSuccess.Should().BeTrue();
            var e = _adicionadas.Should().ContainSingle().Subject;
            (e.AplicacaoId, e.CodigoFatia, e.SemFlag, e.ExcluidaPorSub, e.ExcluidaPorNome, e.ExcluidaEm, e.MotivoExclusao)
                .Should().Be((AppId, "B3", semFlag, "sub-9", "Beto", T0, "Fatia substituída por outra abordagem"));
            _auditoria.Received(1).Registrar(Arg.Any<string>(), Arg.Is<Guid>(g => g == e.PublicId), Arg.Is<AcaoAuditoria>(a => a == AcaoAuditoria.Alterou), Arg.Is<object?>(o => o == null), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.AplicacaoId == AppId && d.Categoria == CategoriaAuditoria.Liberacao && d.ObjetoCodigo == "B3" && d.UsuarioNome == "Beto"));
            await _liberacoes.DidNotReceiveWithAnyArgs().AdicionarFlagAsync(default!, default);
            await _liberacoes.DidNotReceiveWithAnyArgs().ObterFlagAsync(default, default!, default);
        }

        [Theory, DisplayName("6: motivo ausente ou fora de 10 a 2000 caracteres: 400 exclusao.motivo-invalido, nada gravado")]
        [InlineData(null)]
        [InlineData("curto")]
        public async Task MotivoInvalido(string? motivo)
        {
            var r = await Excluir(motivo: motivo);

            r.Errors.Should().ContainSingle(e => e.Code == "exclusao.motivo-invalido" && e.Type == TipoErro.Validation);
            _adicionadas.Should().BeEmpty();
            _auditoria.ReceivedCalls().Should().BeEmpty();
        }

        [Fact, DisplayName("5: Fatia já excluída: 409 exclusao.fatia-nao-pronta, sem nada gravado")]
        public async Task JaExcluida()
        {
            _exclusoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>())
                .Returns(FatiaExcluidaEntity.Excluir(AppId, "B3", true, "sub-1", "Ana", "motivo qualquer ok", T0).Value);

            var r = await Excluir();

            r.Errors.Should().ContainSingle(e => e.Code == "exclusao.fatia-nao-pronta" && e.Type == TipoErro.Conflict);
            _adicionadas.Should().BeEmpty();
        }

        [Fact, DisplayName("5: Fatia com LiberacaoDaFatia (aguardando ou liberada): 409 exclusao.fatia-nao-pronta")]
        public async Task ComLiberacao()
        {
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(LiberacaoDaFatiaEntity.Criar(AppId, 20, "B3", false, T0));

            var r = await Excluir();

            r.Errors.Should().ContainSingle(e => e.Code == "exclusao.fatia-nao-pronta");
            _adicionadas.Should().BeEmpty();
        }
    }
}
