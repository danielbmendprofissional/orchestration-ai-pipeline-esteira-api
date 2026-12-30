using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    // Persistido como texto em kebab-case (aplicado, aplicando, falhou).
    public enum EstadoDoFlag { Aplicado, Aplicando, Falhou }

    // Uma Fatia e o valor do flag dela em produção, para montar o `feature_flags`.
    public sealed record FlagDeProducao(string CodigoFatia, bool Ligado);

    // E7.5: o que o leitor de divergência compara: o valor do banco e se a pipeline de aplicação ainda está em curso.
    public sealed record FlagParaLeitura(string CodigoFatia, bool Ligado, EstadoDoFlag Estado, DateTime AtualizadoEm = default);

    // E7 (spec 09, "Dados"): o estado do flag de produção de uma Fatia num Projeto; a fonte da verdade é o banco (ADR-0025).
    // Só `producao` por ora. O token de concorrência é o xmin (configuration); índice único ProjetoId+Ambiente+CodigoFatia.
    public sealed class FlagDoAmbienteEntity : EntityBase
    {
        private FlagDoAmbienteEntity() { }

        public long ProjetoId { get; private set; }
        public AmbienteDeploy Ambiente { get; private set; }
        public string CodigoFatia { get; private set; } = default!;
        public bool Ligado { get; private set; }
        public EstadoDoFlag Estado { get; private set; }
        public DateTime AtualizadoEm { get; private set; }
        public string? AtualizadoPorSub { get; private set; }

        // Nasce com a intenção gravada (`aplicando`): a pipeline ainda vai aplicar no cluster.
        public static FlagDoAmbienteEntity Criar(long projetoId, string codigoFatia, bool ligado, string? porSub, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(codigoFatia, nameof(codigoFatia));

            return new FlagDoAmbienteEntity
            {
                ProjetoId = projetoId,
                Ambiente = AmbienteDeploy.Producao,
                CodigoFatia = codigoFatia.Trim().ToUpperInvariant(),
                Ligado = ligado,
                Estado = EstadoDoFlag.Aplicando,
                AtualizadoEm = em,
                AtualizadoPorSub = porSub
            };
        }

        // ADR-0029: o front que ficou para depois nasce desligado e sem pipeline a esperar (o flag ausente no cluster já é desligado).
        public static FlagDoAmbienteEntity CriarRetido(long projetoId, string codigoFatia, string? porSub, DateTime em)
        {
            var flag = Criar(projetoId, codigoFatia, false, porSub, em);
            flag.Estado = EstadoDoFlag.Aplicado;
            return flag;
        }

        public Result Ligar(string? porSub, DateTime em) => Comandar(true, porSub, em);

        public Result Desligar(string? porSub, DateTime em) => Comandar(false, porSub, em);

        // E6: o Rollback reescreve o flag de produção do Projeto. Vale mesmo com a aplicação anterior em curso (a Ação `reverter` aplica o estado completo).
        public void DesligarPorRollback(string? porSub, DateTime em)
        {
            Ligado = false;
            Estado = EstadoDoFlag.Aplicando;
            AtualizadoPorSub = porSub;
            AtualizadoEm = em;
        }

        // Reaplica o estado que o banco já tem (o cluster é que divergiu ou falhou).
        public Result Reaplicar(string? porSub, DateTime em) => Comandar(Ligado, porSub, em);

        // Confere sem gravar se há comando possível agora (nenhum com a pipeline ainda aplicando).
        public Result PodeComandar()
            => Estado == EstadoDoFlag.Aplicando
                ? Result.Falha(new Erro("flag.em-aplicacao", "O flag está sendo aplicado; aguarde a pipeline terminar.", TipoErro.Conflict))
                : Result.Sucesso();

        public Result MarcarAplicado(DateTime em) => Resolver(EstadoDoFlag.Aplicado, em);

        public Result MarcarFalhou(DateTime em) => Resolver(EstadoDoFlag.Falhou, em);

        private Result Comandar(bool ligado, string? porSub, DateTime em)
        {
            if (Estado == EstadoDoFlag.Aplicando)
                return Result.Falha(new Erro("flag.em-aplicacao", "O flag está sendo aplicado; aguarde a pipeline terminar.", TipoErro.Conflict));

            Ligado = ligado;
            Estado = EstadoDoFlag.Aplicando;
            AtualizadoPorSub = porSub;
            AtualizadoEm = em;
            return Result.Sucesso();
        }

        // Resultado da pipeline: aplicando -> aplicado | falhou. Repetir o mesmo destino é idempotente (reentrega do webhook).
        private Result Resolver(EstadoDoFlag destino, DateTime em)
        {
            if (Estado == destino)
                return Result.Sucesso();
            if (Estado != EstadoDoFlag.Aplicando)
                return Result.Falha(new Erro("flag.transicao-invalida", $"O flag não pode ir de {Estado} para {destino}.", TipoErro.Conflict));

            Estado = destino;
            AtualizadoEm = em;
            return Result.Sucesso();
        }
    }
}
