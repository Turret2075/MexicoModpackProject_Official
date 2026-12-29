using UnityEngine;

namespace Prefabs.Reefscape.Robots.Mods.MexicoModpack.HarRobot
{
    /*
     * Valores de cada asset (un ScriptableObject por setpoint) tomados de HighAltitudeConstants
     * (código real 2025 offseason). El código real tiene el elevador en METROS; aquí va en INCHES
     * (1 m = 39.37 in). Lift: m -> in. Wrist: grados sin cambio.
     *
     * Setpoint          elevatorHeight (in)   pivotAngle (deg)   origen real
     * --------------------------------------------------------------------------------
     * stow              0                     0                  INTAKE_REAR
     * algaeStow         0                     0                  ALGAE_HOLD
     * intake            7.874                 20                 L1_INTAKE (0.20 m)
     * stackAlgaeIntake  POR LLENAR            POR LLENAR         lollipop: no está en el código real
     * l1                0                     20                 L1_SCORE
     * l2                11.417                0                  L2 (0.29 m)
     * l3                18.898                0                  L3 (0.48 m)
     * l4                29.724                -10                L4 (0.755 m)
     * lowAlgae          7.874                 42.5               ALGAE_REMOVE_L2 (0.20 m)
     * highAlgae         15.748                42.5               ALGAE_REMOVE_L3 (0.40 m)
     * processor         0                     20                 PROCESSOR_SCORE
     *
     * Notas:
     * - Stack (lollipop): sus valores vienen de Tecdroid (stackAlgaeIntakeSetpoint), convertidos a
     *   las unidades de HAR. Ojo: Tecdroid usa armAngle/armDistance, no elevador/pivot.
     * - Quitados: ground algae (ALGAE_INTAKE_FLOOR), barge/net (NET_SCORE y NET_PREPOS), l4Place.
     */
    [CreateAssetMenu(fileName = "Setpoint", menuName = "Robot/HAR Setpoint", order = 0)]
    public class HARSetpoint : ScriptableObject
    {
        [Tooltip("Inches. Altura del elevador.")] public float elevatorHeight;
        [Tooltip("Degrees. Pivot en el elevador.")] public float pivotAngle;
    }
}
