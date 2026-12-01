using FluentAssertions;
using MiniLIS.Domain.Entities;
using System.Linq;
using Xunit;

namespace MiniLIS.Tests
{
    /// <summary>
    /// Qué declara el informe sobre la acreditación de ENAC (v4.12).
    ///
    /// <para>Las reglas son de CEA-ENAC-01 Rev. 32 y cada prueba cita la cláusula que la
    /// obliga. No son preferencias de maquetación: usar la marca donde no toca es, según el
    /// §11, un incumplimiento grave que puede abrir un expediente de suspensión.</para>
    /// </summary>
    public class AcreditacionTests
    {
        private const string Numero = "1234/LE5678";
        private const string Titular = "Servicio de Hematología del Hospital X";

        private static DeclaracionAcreditacion Para(params bool[] tubos)
            => Acreditacion.Para(Numero, Titular, suspendida: false, tubos);

        // ── Cuándo NO se puede declarar nada ────────────────────────────────────────

        [Theory]
        [InlineData(null, Titular)]
        [InlineData("", Titular)]
        [InlineData("   ", Titular)]
        [InlineData(Numero, null)]
        [InlineData(Numero, "")]
        public void Sin_expediente_o_sin_titular_el_informe_no_declara_nada(string? numero, string? titular)
        {
            // §5.2.f prohíbe la marca en documentos que no identifiquen al titular. Y un
            // «Nº » en blanco sería peor que callar: parecería una acreditación real.
            var d = Acreditacion.Para(numero, titular, suspendida: false, new[] { true, true });

            d.EstaVacia.Should().BeTrue();
            d.HayReferencia.Should().BeFalse();
        }

        [Fact]
        public void Sin_ningun_tubo_acreditado_no_hay_marca()
        {
            // §5.2.a: prohibida en informes que no incluyan ninguna actividad acreditada.
            var d = Para(false, false);

            d.HayReferencia.Should().BeFalse();
            d.Leyenda.Should().BeEmpty("sin marca no hay nada que matizar con una leyenda");
        }

        [Fact]
        public void Un_informe_sin_tubos_no_lleva_marca()
        {
            // El caso real del informe de muestra rechazada: no contiene análisis, así que
            // por el §5.2.a no puede llevar marca.
            Para().HayReferencia.Should().BeFalse();
        }

        [Fact]
        public void Con_la_acreditacion_suspendida_se_retira_la_marca_y_se_advierte()
        {
            // §5.2.i retira la marca; §6.3.c obliga a la advertencia.
            var d = Acreditacion.Para(Numero, Titular, suspendida: true, new[] { true, true });

            d.HayReferencia.Should().BeFalse();
            d.Leyenda.Should().Be(Acreditacion.LeyendaSuspension);
            d.MarcarTubosNoAcreditados.Should().BeFalse();
        }

        // ── Todo acreditado ─────────────────────────────────────────────────────────

        [Fact]
        public void Con_todo_acreditado_hay_referencia_y_no_hay_nada_marcado()
        {
            var d = Para(true, true, true);

            d.HayReferencia.Should().BeTrue();
            d.Titular.Should().Be(Titular);
            d.MarcarTubosNoAcreditados.Should().BeFalse();
            d.MarcarConclusion.Should().BeFalse("la interpretación está amparada si lo está todo lo empleado");
            d.Leyenda.Should().BeEmpty();
        }

        // ── Mezcla ──────────────────────────────────────────────────────────────────

        [Fact]
        public void Con_mezcla_se_marcan_los_tubos_y_tambien_la_conclusion()
        {
            // §9.1.a para los análisis. Y §9.1.d para la interpretación: el laboratorio solo
            // da por acreditada la interpretación cuando todo lo empleado lo está, así que en
            // cuanto hay un tubo fuera, la conclusión va marcada.
            var d = Para(true, false, true);

            d.HayReferencia.Should().BeTrue("sigue habiendo actividad acreditada en el informe");
            d.MarcarTubosNoAcreditados.Should().BeTrue();
            d.MarcarConclusion.Should().BeTrue();
            d.Leyenda.Should().Be(Acreditacion.LeyendaNoAmparadas);
        }

        // ── Literalidad de las frases ───────────────────────────────────────────────

        [Fact]
        public void La_frase_es_la_del_apartado_10_2_sin_reformular()
        {
            // §10.2: «La frase usada debe ser idéntica a la indicada». Si alguien la
            // reescribe, esta prueba lo para.
            Acreditacion.Frase("1234/LE5678").Should()
                .Be("Laboratorio acreditado por ENAC con acreditación Nº 1234/LE5678 " +
                    "de acuerdo a la norma UNE-EN ISO 15189");
        }

        [Fact]
        public void Las_leyendas_son_las_literales_del_documento()
        {
            Acreditacion.LeyendaNoAmparadas.Should()
                .Be("Las actividades marcadas no están amparadas por la acreditación de ENAC.");
            Acreditacion.LeyendaSuspension.Should()
                .Be("El contenido del presente informe no está cubierto por la acreditación de ENAC " +
                    "ni por sus acuerdos internacionales de reconocimiento.");
        }

        [Fact]
        public void El_numero_se_recorta_pero_no_se_altera()
        {
            Acreditacion.Frase("  1234/LE5678  ").Should().Contain("Nº 1234/LE5678 de acuerdo");
        }
    }
}
