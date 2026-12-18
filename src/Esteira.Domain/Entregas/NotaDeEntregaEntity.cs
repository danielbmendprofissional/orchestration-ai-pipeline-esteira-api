using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    public enum OrigemDaNota { Gerada, Editada }

    // E5 (spec 08-notas-de-entrega.md): Nota de entrega de uma Fatia dentro de um Fluxo, em linguagem de produto. Texto puro.
    // Versao é o token de concorrência (edição × edição, edição × regeneração): quem grava com a Versao velha perde.
    // A unicidade FluxoId+CodigoFatia é o índice único do banco (duas gerações simultâneas).
    public sealed class NotaDeEntregaEntity : EntityBase
    {
        public const int LimiteDoTitulo = 200;
        public const int LimiteDoTexto = 4000;

        // E7: a Nota da Fatia selecionada para liberar deixa de ser editável e regenerável.
        public static readonly Erro Travada = new("nota.travada", "A Nota foi travada pela Liberação e não aceita mais edição.", TipoErro.Conflict);

        private NotaDeEntregaEntity() { }

        public long FluxoId { get; private set; }
        // Em maiúsculo, igual ao FluxoFatia.
        public string CodigoFatia { get; private set; } = default!;
        public string Titulo { get; private set; } = default!;
        public string Texto { get; private set; } = default!;
        public OrigemDaNota Origem { get; private set; }
        public DateTime GeradaEm { get; private set; }
        public DateTime? EditadaEm { get; private set; }
        public string? EditadaPorSub { get; private set; }
        public string? EditadaPorNome { get; private set; }
        public int Versao { get; private set; }
        // E7: preenchido quando a Fatia é selecionada para liberar; nunca volta.
        public DateTime? TravadaEm { get; private set; }

        // Idempotente (mantém a primeira data).
        public Result Travar(DateTime em)
        {
            TravadaEm ??= em;
            return Result.Sucesso();
        }

        public static Result<NotaDeEntregaEntity> Criar(long fluxoId, string codigoFatia, string titulo, string texto, DateTime geradaEm)
        {
            if (string.IsNullOrWhiteSpace(codigoFatia))
                return Result<NotaDeEntregaEntity>.Falha(new Erro("notas.codigo-invalido", "A Nota precisa do código da Fatia.", TipoErro.Validation));
            var invalido = Validar(titulo, texto);
            if (invalido is not null)
                return Result<NotaDeEntregaEntity>.Falha(invalido);

            return Result<NotaDeEntregaEntity>.Sucesso(new NotaDeEntregaEntity
            {
                FluxoId = fluxoId,
                CodigoFatia = codigoFatia.Trim().ToUpperInvariant(),
                Titulo = titulo,
                Texto = texto,
                Origem = OrigemDaNota.Gerada,
                GeradaEm = geradaEm,
                Versao = 1
            });
        }

        // Critério 9: texto vazio ou > 4000 -> notas.texto-invalido, nada muda.
        public Result Editar(string texto, string sub, string nome, DateTime em)
        {
            if (TravadaEm is not null)
                return Result.Falha(Travada);

            var invalido = ValidarTexto(texto);
            if (invalido is not null)
                return Result.Falha(invalido);

            Texto = texto;
            Origem = OrigemDaNota.Editada;
            EditadaEm = em;
            EditadaPorSub = sub;
            EditadaPorNome = nome;
            Versao++;
            return Result.Sucesso();
        }

        // Descarta a edição e volta ao título e texto montados pela Esteira.
        public Result Regenerar(string tituloMontado, string textoMontado)
        {
            if (TravadaEm is not null)
                return Result.Falha(Travada);

            var invalido = Validar(tituloMontado, textoMontado);
            if (invalido is not null)
                return Result.Falha(invalido);

            Titulo = tituloMontado;
            Texto = textoMontado;
            Origem = OrigemDaNota.Gerada;
            EditadaEm = null;
            EditadaPorSub = null;
            EditadaPorNome = null;
            Versao++;
            return Result.Sucesso();
        }

        private static Erro? Validar(string titulo, string texto)
        {
            if (string.IsNullOrWhiteSpace(titulo) || titulo.Length > LimiteDoTitulo)
                return new Erro("notas.titulo-invalido", $"O título da Nota tem de 1 a {LimiteDoTitulo} caracteres.", TipoErro.Validation);
            return ValidarTexto(texto);
        }

        private static Erro? ValidarTexto(string? texto)
            => string.IsNullOrWhiteSpace(texto) || texto.Length > LimiteDoTexto
                ? new Erro("notas.texto-invalido", $"O texto da Nota tem de 1 a {LimiteDoTexto} caracteres.", TipoErro.Validation)
                : null;
    }
}
