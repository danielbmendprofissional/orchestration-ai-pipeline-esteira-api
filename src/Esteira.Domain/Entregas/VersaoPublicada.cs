using System.Text.RegularExpressions;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    // E4b (ADR-0023): versão `X.Y.Z` do Artefato publicado, sem "v". Não confundir com VersaoAplicacaoValueObject (major `vN` da Aplicação).
    public sealed partial record VersaoPublicada : IComparable<VersaoPublicada>
    {
        private VersaoPublicada(int x, int y, int z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public int X { get; }
        public int Y { get; }
        public int Z { get; }

        public static Result<VersaoPublicada> Criar(string texto)
        {
            var m = texto is null ? null : Formato().Match(texto);
            if (m is null || !m.Success
                || !int.TryParse(m.Groups[1].Value, out var x) || !int.TryParse(m.Groups[2].Value, out var y) || !int.TryParse(m.Groups[3].Value, out var z))
                return new Erro("versao.invalida", $"Versão inválida: '{texto}'. Use X.Y.Z, sem \"v\" nem zeros à esquerda.", TipoErro.Validation);

            return Result<VersaoPublicada>.Sucesso(new(x, y, z));
        }

        // Sem versão no Projeto, a primeira é sempre 1.0.0, qualquer que seja o tipo. Minor soma 1 no Y e zera o Z; major soma 1 no X e zera Y e Z.
        public static VersaoPublicada Proxima(TipoMudanca tipo, VersaoPublicada? maior)
        {
            Guard.AgainstInvalidEnum<TipoMudanca>(tipo, nameof(tipo));

            if (tipo == TipoMudanca.Patch)
                return ProximaPatch(maior);
            if (maior is null)
                return new(1, 0, 0);

            return tipo == TipoMudanca.Major ? new(maior.X + 1, 0, 0) : new(maior.X, maior.Y + 1, 0);
        }

        // Hotfix (E3c): soma 1 no Z.
        public static VersaoPublicada ProximaPatch(VersaoPublicada? maior)
            => maior is null ? new(1, 0, 0) : new(maior.X, maior.Y, maior.Z + 1);

        public int CompareTo(VersaoPublicada? outra)
        {
            if (outra is null) return 1;
            var c = X.CompareTo(outra.X);
            if (c != 0) return c;
            c = Y.CompareTo(outra.Y);
            return c != 0 ? c : Z.CompareTo(outra.Z);
        }

        public override string ToString() => $"{X}.{Y}.{Z}";

        [GeneratedRegex(@"^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$")]
        private static partial Regex Formato();
    }
}
