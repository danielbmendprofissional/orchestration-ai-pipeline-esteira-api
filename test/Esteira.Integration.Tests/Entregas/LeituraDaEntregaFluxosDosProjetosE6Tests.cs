using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E6 review: PostgreSQL real. A leitura da Entrega só carrega os Fluxos dos Projetos (alvo, `contract`) e as dependências com a E6 ligada,
    // e só os necessários: o da Entrega, o alvo e os publicados entre o alvo e o revertido, sem o histórico mais antigo.
    [Trait("Fatia", "E6")]
    public class LeituraDaEntregaFluxosDosProjetosE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime T0 = CenarioDeEntrega.T0;

        private static IOpcoesDaOrquestracao Opcoes(bool e6)
        {
            var o = Substitute.For<IOpcoesDaOrquestracao>();
            o.E4Ligada.Returns(true);
            o.E6Ligada.Returns(e6);
            return o;
        }

        private static void Prd(FluxoEntity f, int minutos = 2)
        {
            f.RegistrarSha(new string('a', 40));
            f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0.AddMinutes(1));
            f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(minutos));
        }

        // Quatro Entregas antigas do Projeto (3 publicadas, 1 não) e a observada, a mais nova.
        private async Task<(CenarioDeEntrega C, EntregaEntity Observada, List<EntregaEntity> Antigas)> CenarioAsync(int minutosDaTerceira = 2)
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            var antigas = new List<EntregaEntity>();
            await using var ctx = ContextoDoCadastro.Novo(infra);
            for (var i = 0; i < 4; i++)
            {
                var e = EntregaEntity.Abrir(c.Aplicacao, c.Pessoa,
                    [new FluxoDaEntrega(c.Projetos[0], true, TipoMudanca.Minor, [new FatiaDaEntrega($"A{i}", false)])], T0.AddDays(-1)).Value;
                if (i < 3)
                    Prd(e.Fluxos[0], i == 2 ? minutosDaTerceira : 2);
                await new EntregaRepositorio(ctx).AdicionarAsync(e, Ct);
                await ctx.SaveChangesAsync(Ct);
                antigas.Add(e);
            }

            var observada = EntregaEntity.Abrir(c.Aplicacao, c.Pessoa,
                [new FluxoDaEntrega(c.Projetos[0], true, TipoMudanca.Minor, [new FatiaDaEntrega("Z9", false)])], T0).Value;
            Prd(observada.Fluxos[0]);
            await new EntregaRepositorio(ctx).AdicionarAsync(observada, Ct);
            await ctx.SaveChangesAsync(Ct);
            return (c, observada, antigas);
        }

        [Fact, DisplayName("1: com a E6 desligada a leitura não carrega os Fluxos dos Projetos nem as dependências")]
        public async Task E6DesligadaNaoCarrega()
        {
            var (_, observada, _) = await CenarioAsync();

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var r = (await new EntregaQuery(leitura, Opcoes(false)).ObterAsync(observada.PublicId, Ct))!;

            r.FluxosDosProjetos.Should().BeNull();
            // A ordem entre Projetos (ADR-0028) vale com ou sem a E6.
            r.Dependencias.Should().BeEmpty();
        }

        [Fact, DisplayName("2: com a E6 ligada carrega só o Fluxo da Entrega e o alvo, sem o histórico mais antigo nem o nunca publicado")]
        public async Task E6LigadaCarregaSoONecessario()
        {
            var (_, observada, antigas) = await CenarioAsync();

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var r = (await new EntregaQuery(leitura, Opcoes(true)).ObterAsync(observada.PublicId, Ct))!;

            r.FluxosDosProjetos!.Select(f => f.Id).Should().BeEquivalentTo([observada.Fluxos[0].Id, antigas[2].Fluxos[0].Id]);
            r.FluxosDosProjetos.Should().OnlyContain(f => f.Etapas.Count > 0 && f.Fatias.Count > 0);
            r.Dependencias.Should().NotBeNull();
        }

        [Fact, DisplayName("3: o publicado entre o alvo e o revertido entra (base do `contract`)")]
        public async Task PublicadoEntreOAlvoEORevertidoEntra()
        {
            var (_, observada, antigas) = await CenarioAsync();
            // O mais recente publicado vira revertido: deixa de ser alvo, mas segue sendo publicado entre o alvo (antigas[1]) e o revertido.
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var e = (await new EntregaRepositorio(ctx).ObterPorPublicIdAsync(antigas[2].PublicId, Ct))!;
                e.Fluxos[0].RegistrarReversao(1, T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var r = (await new EntregaQuery(leitura, Opcoes(true)).ObterAsync(observada.PublicId, Ct))!;

            r.FluxosDosProjetos!.Select(f => f.Id).Should().BeEquivalentTo(
                [observada.Fluxos[0].Id, antigas[2].Fluxos[0].Id, antigas[1].Fluxos[0].Id]);
        }

        [Fact, DisplayName("4: \"posterior\" e \"alvo\" seguem a ordem de publicação, não o Id: o Fluxo de Id menor que publicou depois entra como posterior")]
        public async Task OrdemDePublicacaoNaoOId()
        {
            // A terceira antiga (Id menor que a observada) publica 60 min depois dela: é a mais recente do Projeto; o alvo da observada é a segunda antiga.
            var (_, observada, antigas) = await CenarioAsync(minutosDaTerceira: 60);

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var r = (await new EntregaQuery(leitura, Opcoes(true)).ObterAsync(observada.PublicId, Ct))!;

            r.FluxosDosProjetos!.Select(f => f.Id).Should().BeEquivalentTo(
                [observada.Fluxos[0].Id, antigas[2].Fluxos[0].Id, antigas[1].Fluxos[0].Id]);
        }
    }
}
