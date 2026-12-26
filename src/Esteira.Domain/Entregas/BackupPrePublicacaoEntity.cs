using System.Text.RegularExpressions;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // X4 (spec 19-backups-pre-publicacao.md): o pg_dump que o template fez antes da migration de produção. Um por Fluxo (índice único em
    // FluxoId; o reenvio substitui). Aplicação, Projeto e versão vêm do Fluxo. `Nome` e `Local` são texto de terceiro: nunca em log.
    public sealed partial class BackupPrePublicacaoEntity : EntityBase
    {
        public const int MaxNome = 200;
        public const int MaxLocal = 500;

        private BackupPrePublicacaoEntity() { }

        public long FluxoId { get; private set; }
        public string Nome { get; private set; } = default!;
        public string Local { get; private set; } = default!;
        public DateTime FeitoEm { get; private set; }

        [GeneratedRegex(@"^[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant)]
        private static partial Regex NomeValido();

        public static Result<BackupPrePublicacaoEntity> Criar(long fluxoId, string? nome, string? local, DateTime feitoEm)
        {
            var backup = new BackupPrePublicacaoEntity { FluxoId = fluxoId };
            var r = backup.Substituir(nome, local, feitoEm);
            return r.IsSuccess ? Result<BackupPrePublicacaoEntity>.Sucesso(backup) : Result<BackupPrePublicacaoEntity>.Falha([.. r.Errors]);
        }

        // Valida tudo antes de trocar: inválido não muda nada. Caractere de controle no `Local` não é texto puro (e o NUL o banco recusa).
        public Result Substituir(string? nome, string? local, DateTime feitoEm)
        {
            if (nome is null || nome.Length > MaxNome || !NomeValido().IsMatch(nome)
                || string.IsNullOrWhiteSpace(local) || local.Length > MaxLocal || local.Any(char.IsControl)
                // Surrogate solto vira U+FFFD aqui; o banco recusaria a gravação com 500.
                || string.Concat(local.EnumerateRunes()) != local)
                return Result.Falha(new Erro("pipeline.corpo-invalido", "Campo `backup` inválido.", TipoErro.Validation));

            Nome = nome;
            Local = local;
            FeitoEm = feitoEm;
            return Result.Sucesso();
        }
    }
}
