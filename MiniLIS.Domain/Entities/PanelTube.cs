using System.ComponentModel.DataAnnotations;
using MiniLIS.Domain.Common;

namespace MiniLIS.Domain.Entities
{
    public class PanelTube : AuditableEntity
    {
        public int Id { get; set; }

        public int PanelVersionId { get; set; }
        public PanelVersion PanelVersion { get; set; } = null!;

        public int TubeNumber { get; set; } // 1, 2, 3…

        /// <summary>Resumen de la combinación de anticuerpos ("16/13/34/11b/45/117/DR/10"). Solo
        /// orientativo: no identifica por sí solo una fórmula (clon, fluorocromo, volumen). La
        /// identificación inequívoca es FormulaCode + FormulaRevision, que remiten al QMS.</summary>
        [Required]
        [MaxLength(300)]
        public string MarkerList { get; set; } = string.Empty; // "8+lambda/56+kappa/5/3/19/20+4/45/38"

        [MaxLength(200)]
        public string? Notes { get; set; }

        /// <summary>
        /// El analisis de este tubo esta dentro del alcance acreditado (v4.12).
        ///
        /// <para>Es lo que decide si el informe lleva la referencia a ENAC y que se marca con
        /// asterisco; <see cref="Notes"/> sigue siendo un comentario libre y ya no declara
        /// nada. Una declaracion de alcance no puede depender de como este redactada una nota
        /// que cualquiera puede editar: el §11 de CEA-ENAC-01 pone en el laboratorio la carga
        /// de demostrar que la marca solo se usa en actividades cubiertas.</para>
        ///
        /// <para>Arranca en false para todos los tubos ya definidos, tambien para los que su
        /// nota diga «Acreditado»: deducirlo del texto podria declarar acreditado lo que no lo
        /// esta, que el §11 trata como incumplimiento grave. Lo marca el laboratorio tubo a
        /// tubo, y hasta entonces el informe sale sin referencia a ENAC.</para>
        /// </summary>
        public bool IsAccredited { get; set; } = false;

        /// <summary>Tubo de ampliación, no siempre necesario para completar el estudio.</summary>
        public bool IsOptional { get; set; } = false;

        /// <summary>Fórmula del cóctel del tubo en el QMS y su revisión (v4).</summary>
        [MaxLength(50)]
        public string? FormulaCode { get; set; }
        [MaxLength(20)]
        public string? FormulaRevision { get; set; }
    }
}
