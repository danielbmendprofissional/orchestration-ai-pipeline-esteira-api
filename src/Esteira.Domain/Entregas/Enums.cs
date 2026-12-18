namespace Esteira.Domain.Entregas
{
    // Persistidos como texto em kebab-case (aberta / minor).
    public enum SituacaoEntrega { Aberta, Encerrada, Cancelada }

    // E6: o que acontece com o código das Fatias de um Fluxo cancelado. Persistido como texto (reverter / absorver).
    public enum DestinoDoCodigo { Reverter, Absorver }

    public enum TipoMudanca { Minor, Major }
}
