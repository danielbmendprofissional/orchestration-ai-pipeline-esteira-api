using Esteira.AcL.GitLab;
using Esteira.Application.Entregas.Execucoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;
using AwesomeAssertions;

namespace Esteira.Application.Tests.Entregas
{
    public sealed class LeitorDeExecucaoTests
    {
        private static readonly ProjetoNoGitLab Projeto = new("grupo", 1);
        private const string Recusa = "[ERRO] A Esteira respondeu HTTP 422 em /resultado:";

        private sealed class GitLabFalso(IReadOnlyList<JobGitLabDto> jobs, Dictionary<long, string[]> erros) : IExecucoesDoGitLab
        {
            public Task<Result<IReadOnlyList<JobGitLabDto>>> ListarJobsAsync(string g, long p, long pipeline, CancellationToken ct = default)
                => Task.FromResult(Result<IReadOnlyList<JobGitLabDto>>.Sucesso(jobs));

            public Task<Result<IReadOnlyList<string>>> ListarLinhasDeErroAsync(string g, long p, long job, CancellationToken ct = default)
                => Task.FromResult(Result<IReadOnlyList<string>>.Sucesso(erros.GetValueOrDefault(job, [])));

            public Task<Result> ReexecutarJobAsync(string g, long p, long job, CancellationToken ct = default) => Task.FromResult(Result.Sucesso());
        }

        private static async Task<ExecucaoLida> Ler(IReadOnlyList<JobGitLabDto> jobs, Dictionary<long, string[]> erros)
            => (await new LeitorDeExecucao(new GitLabFalso(jobs, erros)).LerAsync(Projeto, 10)).Value;

        [Fact]
        public async Task So_o_registro_falhou_quando_o_unico_erro_e_a_recusa_da_Esteira()
        {
            var lida = await Ler(
                [new(1, "deploy", "success", false), new(2, "esteira-resultado-dast", "failed", false)],
                new() { [2] = [Recusa, "  pipeline.processo-nao-suportado: não aceito"] });

            lida.SoORegistroFalhou.Should().BeTrue();
            lida.JobsSemRegistro.Should().Equal(2);
            lida.Passos.Select(p => (p.Nome, p.Estado)).Should().Equal(("Deploy ", "ok"), ("Registrar na Esteira", "aviso"));
        }

        [Fact]
        public async Task Smoke_reprovado_nao_e_falha_so_de_registro_mesmo_com_a_recusa_junto()
        {
            var lida = await Ler(
                [new(1, "smoke", "failed", false)],
                new() { [1] = ["[ERRO] Não responderam 2xx após 10 tentativas: https://x", Recusa] });

            lida.SoORegistroFalhou.Should().BeFalse();
            lida.Passos.Single().Estado.Should().Be("falhou");
        }

        [Fact]
        public async Task Falha_sem_linha_marcada_nao_e_falha_de_registro()
        {
            var lida = await Ler([new(1, "build", "failed", false)], []);

            lida.SoORegistroFalhou.Should().BeFalse();
        }

        [Fact]
        public void Do_log_saem_so_as_linhas_marcadas_e_o_detalhe_delas()
        {
            var log = "2027-01-01T18:34:10.811835Z 01O [INFO] token=abc\n"
                + "2027-01-01T18:34:11.000000Z 01O \u001b[31m[ERRO] A Esteira respondeu HTTP 422 em /resultado:\u001b[0m\n"
                + "2027-01-01T18:34:11.000001Z 01O   codigo: mensagem\n"
                + "2027-01-01T18:34:12.000000Z 00O ERROR: Job failed\n"
                + "$ echo \"[ERRO] comando ecoado\"\n";

            GitLabHttp.LinhasDeErro(log).Should().Equal("[ERRO] A Esteira respondeu HTTP 422 em /resultado:", "  codigo: mensagem");
        }
    }
}
