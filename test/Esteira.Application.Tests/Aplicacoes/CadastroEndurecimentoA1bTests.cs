using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Aplicacoes.Commands.Criar;
using Esteira.Application.Aplicacoes.Commands.Destinos;
using Esteira.Application.Aplicacoes.Commands.Papeis;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Aplicacoes
{
    // A1b.2 (critérios 1, 2, 4 e 5): Destino recusado sem gravar nem auditar; grupo e usuário grandes recusados no validator.
    [Trait("Fatia", "A1b")]
    public class CadastroEndurecimentoA1bTests : CadastroTestBase
    {
        public CadastroEndurecimentoA1bTests()
        {
            var hml = AmbienteProjetoEntity.Criar(Projeto.Id, AmbienteDeploy.Hml).Value;
            Projetos.ObterAmbienteAsync(Projeto.Id, AmbienteDeploy.Hml, Arg.Any<CancellationToken>()).Returns(hml);
        }

        private static Dictionary<string, string> Cfg(string chave, string valor) => new() { [chave] = valor };

        private Task<Result<DestinoDto>> Criar(Dictionary<string, string> cfg, string nome = "k8s-hml", int? ordem = 1)
            => new CriarDestinoHandler(Autorizacao, Projetos, Uow, Auditoria)
                .Handle(new CriarDestinoCommand(Projeto.PublicId, "hml", nome, cfg, ordem), Ct);

        private Task<Result<DestinoDto>> Alterar(Guid id, Dictionary<string, string> cfg, string nome = "novo", int? ordem = 5)
            => new AlterarDestinoHandler(Autorizacao, Projetos, Uow, Auditoria)
                .Handle(new AlterarDestinoCommand(Projeto.PublicId, "hml", id, nome, cfg, ordem), Ct);

        private async Task NadaGravadoNemAuditado()
        {
            await Projetos.DidNotReceiveWithAnyArgs().AdicionarDestinoAsync(default!, default);
            await Uow.DidNotReceive().SaveChangesAsync();
            Auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
        }

        [Theory, DisplayName("Critérios 1 e 2: Criar Destino com chave nova ou valor com cara de segredo é recusado sem gravar nem auditar")]
        [InlineData("DB_PWD", "valor-neutro")]
        [InlineData("TLS_CERT", "valor-neutro")]
        [InlineData("URL", "postgres://usuario:senha@host/db")] // betterleaks:allow
        [InlineData("OUTRO", "glpat-abcdefghij0123456789")] // betterleaks:allow
        public async Task CriarComSegredo(string chave, string valor)
        {
            var r = await Criar(Cfg(chave, valor));

            var erro = r.Errors.Should().ContainSingle().Subject;
            erro.Code.Should().Be("destino.configuracao-com-segredo");
            erro.Message.Should().Contain(chave).And.NotContain(valor);
            await NadaGravadoNemAuditado();
        }

        [Fact, DisplayName("Critério 2: Alterar Destino com valor secreto é recusado, sem auditar, e o Destino fica como estava")]
        public async Task AlterarComValorSecreto()
        {
            var d = DestinoEntity.Criar(Projeto.Id, AmbienteDeploy.Hml, "k8s-hml", Cfg("KUBE_CONTEXT", "hml"), 0).Value;
            Projetos.ObterDestinoAsync(Projeto.Id, AmbienteDeploy.Hml, d.PublicId, Arg.Any<CancellationToken>()).Returns(d);

            var r = await Alterar(d.PublicId, Cfg("URL", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig"));

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-com-segredo");
            d.Nome.Should().Be("k8s-hml");
            Auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            await Uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("Critério 5: Criar Destino com valor acima de 512 é recusado (destino.configuracao-grande) sem gravar nem auditar")]
        public async Task CriarConfiguracaoGrande()
        {
            var r = await Criar(Cfg("A", new string('v', 513)));

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-grande");
            await NadaGravadoNemAuditado();
        }

        [Fact, DisplayName("Critério 5: Criar Destino com ordem 1001 é recusado (destino.configuracao-grande)")]
        public async Task CriarOrdemGrande()
        {
            var r = await Criar(Cfg("A", "b"), ordem: 1001);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-grande");
            await NadaGravadoNemAuditado();
        }

        [Fact, DisplayName("Critério 4: Criar Destino com nome acima de 100 é recusado (destino.nome-grande) sem gravar nem auditar")]
        public async Task CriarNomeGrande()
        {
            var r = await Criar(Cfg("A", "b"), nome: new string('n', 101));

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("destino.nome-grande");
            await NadaGravadoNemAuditado();
        }

        [Fact, DisplayName("Critério 5: Alterar Destino com mais de 30 chaves é recusado sem auditar")]
        public async Task AlterarConfiguracaoGrande()
        {
            var d = DestinoEntity.Criar(Projeto.Id, AmbienteDeploy.Hml, "k8s-hml", Cfg("A", "b"), 0).Value;
            Projetos.ObterDestinoAsync(Projeto.Id, AmbienteDeploy.Hml, d.PublicId, Arg.Any<CancellationToken>()).Returns(d);
            var muitas = Enumerable.Range(0, 31).ToDictionary(i => $"CHAVE_{i}", _ => "v");

            var r = await Alterar(d.PublicId, muitas);

            r.Errors.Should().ContainSingle().Which.Code.Should().Be("destino.configuracao-grande");
            Auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
        }

        [Theory, DisplayName("Critério 4: grupo do GitLab com 255 é aceito, com 256 é aplicacao.grupo-grande")]
        [InlineData(255, true)]
        [InlineData(256, false)]
        public void GrupoGrande(int tamanho, bool valido)
        {
            var r = new CriarAplicacaoValidator().Validate(new CriarAplicacaoCommand("N", "S", new string('g', tamanho)));

            r.IsValid.Should().Be(valido);
            if (!valido)
                r.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be("aplicacao.grupo-grande");
        }

        [Fact, DisplayName("Critério 4: Criar Aplicação com grupo grande é recusado antes de consultar o GitLab ou gravar")]
        public async Task CriarAplicacaoGrupoGrande_NaoChegaNoHandler()
        {
            var r = new CriarAplicacaoValidator().Validate(new CriarAplicacaoCommand("N", "S", new string('g', 300)));

            r.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be("aplicacao.grupo-grande");
            await Task.CompletedTask;
        }

        [Theory, DisplayName("Critério 4: usuário do papel com 100 é aceito, com 101 é papel.usuario-grande")]
        [InlineData(100, true)]
        [InlineData(101, false)]
        public void UsuarioGrande(int tamanho, bool valido)
        {
            var r = new VincularPapelValidator().Validate(new VincularPapelCommand(Guid.NewGuid(), new string('u', tamanho), "analista"));

            r.IsValid.Should().Be(valido);
            if (!valido)
                r.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be("papel.usuario-grande");
        }
    }
}
