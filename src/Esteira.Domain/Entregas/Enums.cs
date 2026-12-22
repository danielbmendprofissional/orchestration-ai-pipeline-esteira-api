namespace Esteira.Domain.Entregas
{
    // Persistidos como texto em kebab-case (aberta / minor).
    public enum SituacaoEntrega { Aberta, Encerrada, Cancelada }

    // E6: o que acontece com o código das Fatias de um Fluxo cancelado. Persistido como texto (reverter / absorver).
    public enum DestinoDoCodigo { Reverter, Absorver }

    // Patch (E3c) é só do hotfix: nunca escolhido nem alterado por uma pessoa.
    public enum TipoMudanca { Minor, Major, Patch }

    // E3c. Persistido como texto (normal / hotfix).
    public enum TipoEntrega { Normal, Hotfix }
}
