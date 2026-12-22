using System.Text.Json.Serialization;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Application.Aguardando
{
    // Ordem de exibição da caixa "Aguardando você" (E3b): o valor numérico é a ordem das seções.
    public enum SecaoDaCaixa { Decisoes = 0, ParaCorrigir = 1, ParaAcompanhar = 2 }

    // O que o leitor pode fazer com o candidato: `Ve` decide se o item aparece; `Autoaprovacao` acrescenta o aviso (só o MOR chega aqui).
    public sealed record VereditoDoLeitor(bool Ve, bool Autoaprovacao);

    // Algo que pode esperar por alguém, antes de olhar quem está lendo. Cada fonte (`IFonteDeItens`) devolve os seus; o montador filtra por
    // Aplicação, papel e autoria. `Regra` substitui a regra padrão quando já existe uma no domínio (ex.: PermissoesDoFluxo).
    // `AutorSub`: quem abriu a Entrega, pediu o hotfix ou pediu a Exceção (não decide a própria Decisão, salvo o MOR).
    // Id estável do item: `<tipo>:<id do agregado>[:<etapa>]`.
    public sealed record CandidatoDeItem(
        SecaoDaCaixa Secao, string Tipo, string IdAgregado, string? Etapa, Guid AplicacaoId, string Titulo, string Referencia, string Contexto,
        IReadOnlyList<string> Evidencias, DateTime Desde, PapelAplicacao Papel, OperacaoAplicacao Operacao, IReadOnlyList<string> Acoes,
        string? AutorSub, Func<AcessoAplicacao, string, VereditoDoLeitor>? Regra = null)
    {
        public string Id => Etapa is null ? $"{Tipo}:{IdAgregado}" : $"{Tipo}:{IdAgregado}:{Etapa}";
    }

    // As Aplicações que a pessoa pode ver (já filtradas por papel/MOR e pelo filtro) e quem ela é.
    public sealed record ContextoDaCaixa(IReadOnlyList<AplicacaoNoPainel> Aplicacoes, string Sub, bool EhMor);

    // Uma consulta por tipo de item. Acrescentar um tipo = uma fonte nova registrada; o montador não muda.
    public interface IFonteDeItens
    {
        Task<IReadOnlyList<CandidatoDeItem>> ListarAsync(ContextoDaCaixa contexto, CancellationToken cancellationToken = default);
    }

    // `Secao`: decisoes | para-corrigir | para-acompanhar. `Papel`: o papel que a ação pede (kebab). `Link`: `/aguardando#item=<id>`.
    // `Acoes`: as ações que a folha oferece (aprovar, reprovar, confirmar, liberar). `Aviso`: autoaprovação do MOR.
    public sealed record ItemDaCaixaDto(
        string Id, string Secao, string Tipo, string Titulo, string Referencia, string Contexto, IReadOnlyList<string> Evidencias,
        IdNomeDto Aplicacao, string Papel, int HaMinutos, string Link,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Aviso,
        IReadOnlyList<string> Acoes);
}
