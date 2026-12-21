using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Aplicacoes
{
    public sealed class AplicacaoEntity : EntityBase
    {
        private AplicacaoEntity() { }

        public string Nome { get; private set; } = default!;
        // Sempre normalizada: sem espaços nas pontas, em maiúscula.
        public string Sigla { get; private set; } = default!;
        public long GrupoGitLabId { get; private set; }
        public string GrupoGitLabCaminho { get; private set; } = default!;
        public bool Ativa { get; private set; }
        // Workspace (P1): os dois nulos ou os dois preenchidos; só os métodos abaixo os alteram.
        public long? WorkspaceGitLabId { get; private set; }
        public string? WorkspaceGitLabCaminho { get; private set; }

        // A1b: limites de tamanho (também HasMaxLength nas colunas).
        public const int MaxNome = 120;
        public const int MaxSigla = 20;
        public const int MaxGrupoGitLabCaminho = 255;

        // X3: teto de custo por execução de agente do CI, em US$. Nulo = usa o padrão da Esteira.
        public const decimal TetoCustoMinimoUsd = 0.10m;
        public const decimal TetoCustoMaximoUsd = 50.00m;
        public decimal? TetoCustoAgentesUsd { get; private set; }

        public Result DefinirTetoCusto(decimal? valor)
        {
            if (valor is null)
            {
                TetoCustoAgentesUsd = null;
                return Result.Sucesso();
            }

            var v = valor.Value;
            if (v < TetoCustoMinimoUsd || v > TetoCustoMaximoUsd || decimal.Round(v, 2) != v)
                return Result.Falha(new Erro("aplicacao.teto-invalido", "Informe um teto entre 0,10 e 50,00 (US$), com até 2 casas decimais.", TipoErro.Validation));

            TetoCustoAgentesUsd = v;
            return Result.Sucesso();
        }

        // E8b: prazo da limpeza de uma Fatia excluída, em dias (7 a 365; padrão 30). Passado o prazo a Fatia fica `vencida`.
        public const int PrazoLimpezaPadraoDias = 30;
        public const int PrazoLimpezaMinimoDias = 7;
        public const int PrazoLimpezaMaximoDias = 365;
        public int PrazoLimpezaDias { get; private set; } = PrazoLimpezaPadraoDias;

        // Nulo restaura o padrão (30).
        public Result DefinirPrazoLimpeza(int? dias)
        {
            if (dias is null)
            {
                PrazoLimpezaDias = PrazoLimpezaPadraoDias;
                return Result.Sucesso();
            }

            if (dias < PrazoLimpezaMinimoDias || dias > PrazoLimpezaMaximoDias)
                return Result.Falha(new Erro("aplicacao.prazo-limpeza-invalido", "Informe um prazo de limpeza de 7 a 365 dias.", TipoErro.Validation));

            PrazoLimpezaDias = dias.Value;
            return Result.Sucesso();
        }

        public Result DefinirWorkspace(long projetoGitLabId, string? caminho)
        {
            if (projetoGitLabId <= 0 || string.IsNullOrWhiteSpace(caminho))
                return Result.Falha(new Erro("aplicacao.workspace-invalido", "Informe o id e o caminho do workspace.", TipoErro.Validation));

            WorkspaceGitLabId = projetoGitLabId;
            WorkspaceGitLabCaminho = caminho.Trim();
            return Result.Sucesso();
        }

        public void LimparWorkspace()
        {
            WorkspaceGitLabId = null;
            WorkspaceGitLabCaminho = null;
        }

        public static string NormalizarSigla(string? sigla) => (sigla ?? string.Empty).Trim().ToUpperInvariant();

        public static Result<AplicacaoEntity> Criar(string nome, string sigla, long grupoGitLabId, string grupoGitLabCaminho)
        {
            var erro = Validar(nome, sigla);
            if (erro is not null)
                return erro;

            return Result<AplicacaoEntity>.Sucesso(new AplicacaoEntity
            {
                Nome = nome.Trim(),
                Sigla = NormalizarSigla(sigla),
                GrupoGitLabId = grupoGitLabId,
                GrupoGitLabCaminho = grupoGitLabCaminho,
                Ativa = true
            });
        }

        public Result Alterar(string nome, string sigla, bool ativa)
        {
            var erro = Validar(nome, sigla);
            if (erro is not null)
                return Result.Falha(erro);

            Nome = nome.Trim();
            Sigla = NormalizarSigla(sigla);
            Ativa = ativa;
            return Result.Sucesso();
        }

        private static Erro? Validar(string? nome, string? sigla)
        {
            if (string.IsNullOrWhiteSpace(nome))
                return new Erro("aplicacao.nome-obrigatorio", "Informe o nome da Aplicação.", TipoErro.Validation);
            if (string.IsNullOrWhiteSpace(sigla))
                return new Erro("aplicacao.sigla-obrigatoria", "Informe a sigla da Aplicação.", TipoErro.Validation);
            if (nome.Trim().Length > MaxNome)
                return new Erro("aplicacao.nome-grande", $"O nome da Aplicação aceita até {MaxNome} caracteres.", TipoErro.Validation);
            if (NormalizarSigla(sigla).Length > MaxSigla)
                return new Erro("aplicacao.sigla-grande", $"A sigla da Aplicação aceita até {MaxSigla} caracteres.", TipoErro.Validation);
            return null;
        }
    }
}
