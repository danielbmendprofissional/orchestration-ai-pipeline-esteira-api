using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Aplicacoes.Commands.AlterarScan;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using NSubstitute;

namespace Esteira.Application.Tests.Aplicacoes
{
    // ADR-0031: o scan DAST é escolhido por Projeto, por quem edita a Política.
    public class AlterarScanTests : CadastroTestBase
    {
        private Task<Esteira.Domain.Common.Resultados.Result<ProjetoResumoDto>> Alterar(string scan)
            => new AlterarScanHandler(Autorizacao, Projetos, Auditoria).Handle(new AlterarScanCommand(Projeto.PublicId, scan), Ct);

        public AlterarScanTests() => Autorizacao.AutorizarAsync(AplicacaoId, OperacaoAplicacao.EditarPolitica, Arg.Any<CancellationToken>())
            .Returns(Esteira.Domain.Common.Resultados.Result.Sucesso());

        [Fact, DisplayName("Projeto novo nasce no superficial")]
        public void Padrao() => Projeto.Scan.Should().Be(ScanDast.Superficial);

        [Theory, DisplayName("Troca o scan, audita como Política e pede a permissão da Política")]
        [InlineData("completo", ScanDast.Completo)]
        [InlineData("desligado", ScanDast.Desligado)]
        public async Task Troca(string texto, ScanDast esperado)
        {
            var r = await Alterar(texto);

            r.IsSuccess.Should().BeTrue();
            Projeto.Scan.Should().Be(esperado);
            await Autorizacao.Received(1).AutorizarAsync(Projeto.AplicacaoId, OperacaoAplicacao.EditarPolitica, Arg.Any<CancellationToken>());
            Auditoria.Received(1).Registrar("ScanDast", Projeto.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Politica));
        }

        [Fact, DisplayName("Mesma escolha não gera auditoria")]
        public async Task SemMudanca()
        {
            (await Alterar("superficial")).IsSuccess.Should().BeTrue();

            Auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
        }

        [Fact, DisplayName("Repositório da própria Esteira não tem a escolha na tela")]
        public async Task DaPropriaEsteira()
        {
            Projeto.GetType().GetProperty(nameof(ProjetoEntity.Caminho))!.SetValue(Projeto, "g/esteira/esteira-api");

            var r = await Alterar("completo");

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("projeto.scan-da-esteira");
            Projeto.Scan.Should().Be(ScanDast.Superficial);
        }
    }
}
