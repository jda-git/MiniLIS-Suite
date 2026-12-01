using System.Collections.Generic;
using System.Linq;

namespace MiniLIS.Domain.Entities
{
    /// <summary>Lo que el informe debe declarar sobre la acreditación: si lleva la referencia a
    /// ENAC, qué hay que marcar y con qué leyenda.</summary>
    public sealed record DeclaracionAcreditacion
    {
        /// <summary>Se imprime la referencia a la condición de acreditado (CEA-ENAC-01 §10.2).</summary>
        public bool HayReferencia { get; init; }

        /// <summary>Titular, tal y como figura en el certificado de acreditación (§6.2.a).</summary>
        public string Titular { get; init; } = "";

        /// <summary>Frase literal del §10.2. No se reformula.</summary>
        public string Referencia { get; init; } = "";

        /// <summary>Los tubos no acreditados llevan el símbolo (§9.1.a).</summary>
        public bool MarcarTubosNoAcreditados { get; init; }

        /// <summary>La conclusión lleva el símbolo: la interpretación solo está amparada cuando
        /// todo lo empleado lo está (§9.1.d).</summary>
        public bool MarcarConclusion { get; init; }

        /// <summary>Leyenda que acompaña al símbolo, o la de acreditación suspendida. Vacía si
        /// no procede ninguna.</summary>
        public string Leyenda { get; init; } = "";

        /// <summary>Nada que imprimir: ni referencia, ni marcas, ni leyenda.</summary>
        public bool EstaVacia => !HayReferencia && !MarcarTubosNoAcreditados
                                 && !MarcarConclusion && Leyenda.Length == 0;
    }

    /// <summary>
    /// Qué declara el informe sobre la acreditación de ENAC, según CEA-ENAC-01 Rev. 32.
    ///
    /// <para>Se calcula aquí, a partir del estado acreditado de cada tubo realmente impreso, y
    /// no se escribe a mano en ningún texto configurable. El motivo es el del §11: la carga de
    /// demostrar que la marca solo se usa en actividades cubiertas recae en el laboratorio, y
    /// una declaración que dependa de que nadie edite una línea no es demostrable. Es además el
    /// mismo error que ya se corrigió en el filtro de estados (v4.11.2): un criterio escrito en
    /// varios sitios acaba divergiendo.</para>
    ///
    /// <para>El texto de las frases es literal. El §10.2 exige que la referencia sea «idéntica a
    /// la indicada» y el §9.1 fija la redacción de las leyendas: no se reformulan ni se
    /// abrevian.</para>
    /// </summary>
    public static class Acreditacion
    {
        /// <summary>Símbolo del §9.1.a. Uno solo para tubos y conclusión: con la leyenda del
        /// §9.1.d («actividades»), que abarca ambos, no hacen falta dos símbolos.</summary>
        public const string Simbolo = "*";

        public const string Norma = "UNE-EN ISO 15189";

        /// <summary>§9.1.d. Cubre tanto los análisis como la interpretación, que es lo que la
        /// cláusula llama «otras actividades no cubiertas (… diagnósticos …)».</summary>
        public const string LeyendaNoAmparadas =
            "Las actividades marcadas no están amparadas por la acreditación de ENAC.";

        /// <summary>§6.3.c, para el periodo de suspensión.</summary>
        public const string LeyendaSuspension =
            "El contenido del presente informe no está cubierto por la acreditación de ENAC " +
            "ni por sus acuerdos internacionales de reconocimiento.";

        /// <summary>Frase del §10.2 en la variante elegida por el laboratorio.</summary>
        public static string Frase(string numero) =>
            $"Laboratorio acreditado por ENAC con acreditación Nº {numero.Trim()} " +
            $"de acuerdo a la norma {Norma}";

        /// <summary>
        /// Decide qué declara un informe concreto.
        /// </summary>
        /// <param name="numero">Nº de expediente configurado.</param>
        /// <param name="titular">Titular literal del certificado.</param>
        /// <param name="suspendida">Acreditación suspendida (§6.3.c).</param>
        /// <param name="tubosAcreditados">Un valor por tubo realmente impreso en el informe.</param>
        public static DeclaracionAcreditacion Para(
            string? numero, string? titular, bool suspendida, IEnumerable<bool> tubosAcreditados)
        {
            var tubos = tubosAcreditados?.ToList() ?? new List<bool>();

            // Sin expediente o sin titular no se puede declarar nada: el §5.2.f prohibe la marca
            // en documentos que no identifiquen al titular, y un «Nº » en blanco seria peor que
            // no decir nada. Mientras falte el dato el informe sale como antes de la v4.12.
            var configurada = !string.IsNullOrWhiteSpace(numero) && !string.IsNullOrWhiteSpace(titular);
            if (!configurada) return new DeclaracionAcreditacion();

            // Suspendida: no hay marca (§5.2.i) y el informe lo advierte (§6.3.c).
            if (suspendida)
                return new DeclaracionAcreditacion { Leyenda = LeyendaSuspension };

            // Sin ningun tubo acreditado no cabe la marca (§5.2.a). Es el caso del panel escrito
            // a mano y el del informe de muestra rechazada, que no contiene analisis.
            if (!tubos.Any(x => x)) return new DeclaracionAcreditacion();

            var todos = tubos.All(x => x);

            return new DeclaracionAcreditacion
            {
                HayReferencia = true,
                Titular = titular!.Trim(),
                Referencia = Frase(numero!),
                // Con todo acreditado no hay nada que marcar, y la interpretacion queda amparada.
                MarcarTubosNoAcreditados = !todos,
                MarcarConclusion = !todos,
                Leyenda = todos ? "" : LeyendaNoAmparadas
            };
        }
    }
}
