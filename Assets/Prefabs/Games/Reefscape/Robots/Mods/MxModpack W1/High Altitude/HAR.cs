using System;
using System.Collections;
using Games.Reefscape.Enums;
using Games.Reefscape.GamePieceSystem;
using Games.Reefscape.Robots;
using MoSimCore.BaseClasses.GameManagement;
using MoSimCore.Enums;
using MoSimLib;
using RobotFramework.Components;
using RobotFramework.Controllers.GamePieceSystem;
using RobotFramework.Controllers.PidSystems;
using RobotFramework.Enums;
using RobotFramework.GamePieceSystem;
using UnityEngine;

/*
HAR (High Altitude), Reefscape.
- Elevador: GenericElevator (de Tecdroid / DEVOLT).
- Pivot en el elevador: GenericJoint con flipDirection y ángulo medido invertido (DEVOLT).
  Sin slew: el Max del PID se queda constante (antes bajaba y no se restauraba entre auto y teleop).
- Intake de coral: un solo AnimationRoller (ROULT). Intake de alga (Stack, LowAlgae, HighAlgae): el mismo roller (Lambot).
- Reglas de piezas (como TitaniumRams):
    * Con alga solo se permite Stow (algaeStow), Processor y Place hasta soltarla.
    * Coral no entra si ya hay alga. Alga sí puede entrar si ya hay coral.
    * Gating e intake usan la pieza realmente agarrada (HasPiece). AlgaeHeldOrEntering solo decide algaeStow en Stow.
- L4 sin Place: el elevador sube a L4 y luego gira el pivot. Al salir de L4 primero gira el pivot.
- Intake de coral igual que TitaniumRams: el pedido se hace en Intake y Stow no lo cancela; otros setpoints sí.
  Intake de alga: solo mientras se presiona. En modo Algae, Intake va a la pose de lollipop (HAR no tiene piso de alga).
- Place (outtake) no mueve el brazo: suelta en la pose actual (como Lambot y TitaniumRams).
- Release: un solo flanco de outtake. Suelta cuando el brazo llega a la pose o cuando pasa releaseTimeout.
- Movimiento por ejes: cada eje espera a llegar a su pose (chequeo tipo DEVOLT), luego un delay universal corto.
Solo maneja una pieza de juego a la vez, salvo coral + alga (ver reglas).
*/

namespace Prefabs.Reefscape.Robots.Mods.MexicoModpack.HarRobot
{
    public class HAR : ReefscapeRobotBase
    {
        [Serializable]
        public class RollerSpeeds
        {
            [Tooltip("Velocidad de los rodillos de coral al intakear.")]
            public float coralIntake = 1000f;
            [Tooltip("Velocidad de los rodillos de coral al anotar.")]
            public float coralOuttake = 1000f;
            [Tooltip("Velocidad de los rodillos de alga al intakear.")]
            public float algaeIntake = 10f;
            [Tooltip("Velocidad de los rodillos de alga al anotar.")]
            public float algaeOuttake = -10f;
        }

        private enum ArmMember { Elevator, Pivot }

        private static readonly ArmMember[] ElevatorThenPivot = { ArmMember.Elevator, ArmMember.Pivot };
        private static readonly ArmMember[] PivotThenElevator = { ArmMember.Pivot, ArmMember.Elevator };
        private static readonly ArmMember[] PivotOnly = { ArmMember.Pivot };

        [Header("Elevator")]
        [SerializeField] private GenericElevator elevator;

        [Header("Pivot (en el elevador)")]
        [SerializeField] private GenericJoint pivotJoint;
        // Valores en el prefab: kP 0.5, kI 0, kD 0.1, Max 2 (los de DEVOLT.prefab).
        [SerializeField] private PidConstants pivotPid;

        [Header("Tolerancias y secuencia")]
        [Tooltip("Inches. Tolerancia para dar por llegado el elevador.")]
        [SerializeField] private float elevatorTolerance = 2f;
        [Tooltip("Inches. Tolerancia del elevador solo para soltar alga.")]
        [SerializeField] private float algaeOuttakeElevatorTolerance = 2f;
        [Tooltip("Degrees. Tolerancia para dar por llegado el pivot.")]
        [SerializeField] private float armTolerance = 10f;
        [Tooltip("Segundos de espera universal después de que un eje llega a su pose.")]
        [SerializeField] private float settleDelay = 0.05f;
        [Tooltip("Segundos entre ejes cuando el robot sale de un nivel de coral (L1-L4) a Stow.")]
        [SerializeField] private float settleDelayFromCoral = 0.05f;
        [Tooltip("Segundos entre ejes cuando el robot va de Stow a un nivel de coral (L1-L4).")]
        [SerializeField] private float settleDelayToCoral = 0.05f;
        [Tooltip("Segundos máximos esperando al elevador en una secuencia. Si se pasa, sigue.")]
        [SerializeField] private float sequenceTimeout = 4f;
        [Tooltip("Segundos máximos esperando al pivot en una secuencia. Independiente del elevador.")]
        [SerializeField] private float pivotSequenceTimeout = 6f;
        [Tooltip("Degrees. Tolerancia del pivot solo dentro de la secuencia (más fina que armTolerance).")]
        [SerializeField] private float sequenceArmTolerance = 2f;
        [Tooltip("Degrees/seg. Por debajo de esto el pivot se considera detenido.")]
        [SerializeField] private float pivotStillDegPerSec = 2f;
        [Tooltip("Segundos máximos esperando a que el brazo llegue a la pose de soltar. Si se pasa, suelta igual.")]
        [SerializeField] private float releaseTimeout = 1.5f;

        [Header("Robot Setpoints")]
        [SerializeField] private HARSetpoint stow;
        [SerializeField] private HARSetpoint algaeStow;
        [SerializeField] private HARSetpoint intake;
        [SerializeField] private HARSetpoint stackAlgaeIntake; // lollipop
        [SerializeField] private HARSetpoint l1;
        [SerializeField] private HARSetpoint l2;
        [SerializeField] private HARSetpoint l3;
        [SerializeField] private HARSetpoint l4;
        [SerializeField] private HARSetpoint lowAlgae;
        [SerializeField] private HARSetpoint highAlgae;
        [SerializeField] private HARSetpoint processor;

        [Header("Game Piece Intakes")]
        [SerializeField] private ReefscapeGamePieceIntake coralIntake;
        [SerializeField] private ReefscapeGamePieceIntake algaeIntake;

        [Header("Game Piece States")]
        [SerializeField] private GamePieceState coralDefaultState;
        [SerializeField] private GamePieceState algaeStowState;

        [Header("Velocidades de rodillos")]
        [SerializeField] private RollerSpeeds rollerSpeeds = new RollerSpeeds();

        [Header("Animation roller (uno, hace coral y alga)")]
        [SerializeField] private GenericAnimationJoint[] animationRollers;
        [Tooltip("Eje del roller. DEVOLT.prefab: animationRollerAxis = 0 (X).")]
        [SerializeField] private JointAxis rollerAxis = JointAxis.X;

        [Header("Release forces (Vector3)")]
        [SerializeField] private Vector3 coralL1ReleaseForce = new Vector3(0, 0, 3f);
        [SerializeField] private Vector3 coralL23ReleaseForce = new Vector3(0, 0, 6f);
        [SerializeField] private Vector3 coralL4ReleaseForce = new Vector3(0, 0, 5f);
        [SerializeField] private Vector3 algaeReleaseForce = new Vector3(0, 0, -3f); // DEVOLT.prefab
        [SerializeField] private Vector3 algaeProcessorReleaseForce = new Vector3(0, 0, -3f); // igual que el default de alga

        [Header("Outtake")]
        [Tooltip("Segundos mínimos que los rodillos corren al anotar.")]
        [SerializeField] private float outtakeMinTime = 0.4f;

        [Header("Audio de rodillos")]
        [SerializeField] private AudioSource rollerSource;
        [SerializeField] private AudioClip coralIntakeClip;
        [SerializeField] private AudioClip coralOuttakeClip;
        [SerializeField] private AudioClip algaeIntakeClip;
        [SerializeField] private AudioClip algaeOuttakeClip;
        [SerializeField] private AudioSource algaeStallSource;
        [SerializeField] private AudioClip algaeStallClip;

        private RobotGamePieceController<ReefscapeGamePiece, ReefscapeGamePieceData>.GamePieceControllerNode _coralController;
        private RobotGamePieceController<ReefscapeGamePiece, ReefscapeGamePieceData>.GamePieceControllerNode _algaeController;

        private float _targetElevatorHeight;
        private float _targetPivotAngle;
        private float _lastPivotAngle;
        private float _pivotSpeed; // deg/seg, calculado por diferencia de ángulo entre frames
        private bool _isPlacing;
        private bool _placingCoral;
        private bool _outtakeWasPressed;
        private bool _releasePending;
        private float _releaseTimer;
        private ReefscapeSetpoints _releaseFrom;

        private HARSetpoint _goalSetpoint;
        private Coroutine _sequence;
        private ReefscapeSetpoints _trackedSetpoint = ReefscapeSetpoints.Stow;
        private ReefscapeSetpoints _fromSetpoint = ReefscapeSetpoints.Stow;

        protected override void Start()
        {
            base.Start();

            // Sin esto, ReefscapeRobotBase manda L2/L3 (y no LowAlgae/HighAlgae) al tener coral, aun en modo Algae.
            superCycler = true;

            pivotJoint.SetPid(pivotPid);
            _lastPivotAngle = pivotJoint.GetSingleAxisAngle(JointAxis.X);

            RobotGamePieceController.SetPreload(coralDefaultState);

            _coralController = RobotGamePieceController.GetPieceByName(ReefscapeGamePieceType.Coral.ToString());
            _algaeController = RobotGamePieceController.GetPieceByName(ReefscapeGamePieceType.Algae.ToString());

            _coralController.gamePieceStates = new[] { coralDefaultState };
            _coralController.intakes.Add(coralIntake);

            _algaeController.gamePieceStates = new[] { algaeStowState };
            _algaeController.intakes.Add(algaeIntake);

            if (rollerSource != null)
            {
                rollerSource.loop = true;
                rollerSource.Stop();
            }
            if (algaeStallSource != null)
            {
                algaeStallSource.clip = algaeStallClip;
                algaeStallSource.loop = true;
                algaeStallSource.Stop();
            }

            SetSetpoint(stow);
        }

        private void LateUpdate()
        {
            pivotJoint.UpdatePid(pivotPid);
        }

        private void FixedUpdate()
        {
            if (_coralController == null || _algaeController == null) return;

            if (BaseGameManager.Instance is null || BaseGameManager.Instance.RobotState == RobotState.Disabled)
            {
                StopAllRollers();
                StopAudio();
                _releasePending = false;
                _outtakeWasPressed = false;
                _coralController.RequestIntake(coralIntake, false);
                return;
            }

            bool intakePressed = IntakeAction != null && IntakeAction.IsPressed();
            bool outtakePressed = OuttakeAction != null && OuttakeAction.IsPressed();
            bool outtakeJustPressed = outtakePressed && !_outtakeWasPressed;
            _outtakeWasPressed = outtakePressed;

            // Giro del pivot: GenericJoint no expone velocidad, así que se mide por cambio de ángulo.
            float pivotAngleNow = pivotJoint.GetSingleAxisAngle(JointAxis.X);
            _pivotSpeed = Mathf.Abs(Mathf.DeltaAngle(pivotAngleNow, _lastPivotAngle)) / Time.fixedDeltaTime;
            _lastPivotAngle = pivotAngleNow;

            // Piezas realmente agarradas: para bloquear setpoints y pedir intake (como TitaniumRams).
            bool hasAlgae = _algaeController.HasPiece();
            bool hasCoral = _coralController.HasPiece();
            // Como TitaniumRams: el coral solo se suelta en modo Coral.
            bool canRelease = hasAlgae || (hasCoral && CurrentRobotMode == ReefscapeRobotMode.Coral);
            // Alga entrando o ya en stow: solo para elegir algaeStow en Stow (evita el rebote a stow).
            bool algaeInRobot = AlgaeHeldOrEntering();

            // Con alga solo se permite Stow (algaeStow), Processor y Place hasta soltarla.
            ReefscapeSetpoints setpoint = CurrentSetpoint;
            if (hasAlgae && setpoint is not (ReefscapeSetpoints.Stow or ReefscapeSetpoints.Processor or ReefscapeSetpoints.Place))
            {
                setpoint = ReefscapeSetpoints.Stow;
                SetState(ReefscapeSetpoints.Stow);
            }

            // Guarda de dónde viene el robot cuando cambia el setpoint (para el orden de movimiento).
            // Place no cuenta: no mueve el brazo, y así al salir de L4 se sigue girando primero el pivot.
            if (setpoint != _trackedSetpoint && setpoint != ReefscapeSetpoints.Place)
            {
                _fromSetpoint = _trackedSetpoint;
                _trackedSetpoint = setpoint;
            }

            // Las piezas siempre se guardan en su stow state.
            _coralController.SetTargetState(coralDefaultState);
            _coralController.MoveIntake(coralIntake, coralDefaultState.stateTarget);
            _algaeController.SetTargetState(algaeStowState);

            switch (setpoint)
            {
                case ReefscapeSetpoints.Stow:
                    // Con alga en el robot el brazo se queda en la pose de algaeStow.
                    SetSetpoint(algaeInRobot ? algaeStow : stow);
                    break;

                case ReefscapeSetpoints.Intake:
                    // Como TitaniumRams: en modo Algae (sin alga) va a la pose de alga, tenga o no coral.
                    SetSetpoint(CurrentRobotMode == ReefscapeRobotMode.Coral || hasAlgae ? intake : stackAlgaeIntake);
                    break;

                case ReefscapeSetpoints.Stack: // lollipop
                    SetSetpoint(stackAlgaeIntake);
                    break;

                case ReefscapeSetpoints.L1:
                    SetSetpoint(l1);
                    break;

                case ReefscapeSetpoints.L2:
                    SetSetpoint(l2);
                    break;

                case ReefscapeSetpoints.L3:
                    SetSetpoint(l3);
                    break;

                case ReefscapeSetpoints.L4:
                    SetSetpoint(l4);
                    break;

                case ReefscapeSetpoints.Place:
                    // Sin SetSetpoint: el brazo se queda donde está (algaeStow incluido).
                    break;

                case ReefscapeSetpoints.LowAlgae:
                    SetSetpoint(lowAlgae);
                    break;

                case ReefscapeSetpoints.HighAlgae:
                    SetSetpoint(highAlgae);
                    break;

                case ReefscapeSetpoints.Processor:
                    SetSetpoint(processor);
                    break;

                default:
                    // Setpoints que HAR no tiene (Barge, Climb, RobotSpecial...): Stow.
                    SetState(ReefscapeSetpoints.Stow);
                    break;
            }

            // Release: L4 y Place. Un flanco de outtake arma el release; suelta al llegar a la pose o al timeout.
            bool scoring = setpoint is ReefscapeSetpoints.L4 or ReefscapeSetpoints.Place;
            if (!scoring || !canRelease) _releasePending = false;

            if (scoring && outtakeJustPressed && canRelease && !_isPlacing)
            {
                _releasePending = true;
                _releaseTimer = 0f;
                _releaseFrom = setpoint == ReefscapeSetpoints.L4 ? ReefscapeSetpoints.L4 : LastSetpoint;
            }

            if (_releasePending && !_isPlacing)
            {
                _releaseTimer += Time.fixedDeltaTime;
                // Con alga se suelta el alga primero, así que usa la tolerancia de alga.
                float tolerance = hasAlgae ? algaeOuttakeElevatorTolerance : elevatorTolerance;
                if (ArmAndElevatorReached(_goalSetpoint, tolerance) || _releaseTimer >= releaseTimeout)
                {
                    _releasePending = false;
                    // Prioridad alga: con alga y coral a la vez se suelta primero el alga.
                    StartCoroutine(PlaceGamePiece(_releaseFrom, !hasAlgae));
                }
            }

            if (elevator != null) elevator.SetTarget(_targetElevatorHeight);
            pivotJoint.SetTargetAngle(_targetPivotAngle).withAxis(JointAxis.X).flipDirection();

            // Pedidos de intake después de aplicar los targets de este frame.
            bool algaeIntakeSetpoint = IsAlgaeRollerSetpoint(setpoint)
                                       || (setpoint == ReefscapeSetpoints.Intake && CurrentRobotMode == ReefscapeRobotMode.Algae);

            // Coral: no entra si ya hay alga ni coral. Alga: no entra si ya hay alga (coral sí se permite).
            bool coralIntaking = intakePressed && setpoint == ReefscapeSetpoints.Intake
                                 && CurrentRobotMode == ReefscapeRobotMode.Coral && !hasCoral && !hasAlgae;
            bool algaeIntaking = intakePressed && algaeIntakeSetpoint && !hasAlgae;

            // Igual que TitaniumRams: Stow no toca el pedido, así un press sigue hasta agarrar coral.
            if (setpoint == ReefscapeSetpoints.Intake)
                _coralController.RequestIntake(coralIntake,
                    CurrentRobotMode == ReefscapeRobotMode.Coral && intakePressed && !hasAlgae);
            else if (setpoint != ReefscapeSetpoints.Stow)
                _coralController.RequestIntake(coralIntake, false);
            _algaeController.RequestIntake(algaeIntake, algaeIntaking);

            UpdateRollers(coralIntaking, algaeIntaking);
            UpdateAudio(coralIntaking, algaeIntaking);
        }

        // Igual que TitaniumRams: el alga cuenta como "en el robot" mientras entra al intake o ya está en stow.
        private bool AlgaeHeldOrEntering()
        {
            return _algaeController.HasPiece()
                   || _algaeController.currentStateNum != 0
                   || (algaeIntake != null && _algaeController.IntakeHasPieces(algaeIntake));
        }

        private void UpdateRollers(bool coralIntaking, bool algaeIntaking)
        {
            // Mientras se anota, la corrutina controla los rodillos.
            if (_isPlacing) return;

            // Un solo roller: la velocidad depende de qué pieza se está intakeando.
            float speed = 0f;
            if (coralIntaking) speed = rollerSpeeds.coralIntake;
            else if (algaeIntaking) speed = rollerSpeeds.algaeIntake;
            SetRollers(animationRollers, speed, rollerAxis);
        }

        // Audio de rodillos: al intakear o anotar (coral o alga). Stall: mientras hay alga en el robot.
        private void UpdateAudio(bool coralIntaking, bool algaeIntaking)
        {
            AudioClip desired = null;
            if (_isPlacing) desired = _placingCoral ? coralOuttakeClip : algaeOuttakeClip;
            else if (coralIntaking) desired = coralIntakeClip;
            else if (algaeIntaking) desired = algaeIntakeClip;

            if (rollerSource != null)
            {
                if (desired == null)
                {
                    if (rollerSource.isPlaying) rollerSource.Stop();
                }
                else
                {
                    if (rollerSource.clip != desired)
                    {
                        rollerSource.Stop();
                        rollerSource.clip = desired;
                    }
                    if (!rollerSource.isPlaying) rollerSource.Play();
                }
            }

            if (algaeStallSource != null)
            {
                bool hasAlgae = _algaeController.HasPiece();
                if (hasAlgae && !algaeStallSource.isPlaying) algaeStallSource.Play();
                else if (!hasAlgae && algaeStallSource.isPlaying) algaeStallSource.Stop();
            }
        }

        private void StopAudio()
        {
            if (rollerSource != null && rollerSource.isPlaying) rollerSource.Stop();
            if (algaeStallSource != null && algaeStallSource.isPlaying) algaeStallSource.Stop();
        }

        private IEnumerator PlaceGamePiece(ReefscapeSetpoints lastSetpoint, bool releasingCoral)
        {
            _isPlacing = true;
            _placingCoral = releasingCoral;

            try
            {
                if (releasingCoral)
                    _coralController.ReleaseGamePieceWithForce(CoralReleaseForce(lastSetpoint));
                else
                {
                    _algaeController.ReleaseGamePieceWithForce(AlgaeReleaseForce(lastSetpoint));
                    // Superciclo: si queda coral, pasa a modo Coral para anotarlo.
                    if (_coralController.HasPiece()) SetRobotMode(ReefscapeRobotMode.Coral);
                }

                // Corre al menos outtakeMinTime y espera a que la pieza salga (timeout 0.5 s).
                float timer = 0f;
                while (timer < outtakeMinTime ||
                       ((_coralController.currentStateNum != 0 || _algaeController.currentStateNum != 0) && timer < 0.5f))
                {
                    ApplyPlaceRollers();
                    timer += Time.deltaTime;
                    yield return null;
                }
            }
            finally
            {
                StopAllRollers();
                _isPlacing = false;
            }
        }

        // Al anotar, el roller usa la velocidad de outtake de la pieza que se está soltando.
        private void ApplyPlaceRollers()
        {
            float speed = _placingCoral ? rollerSpeeds.coralOuttake : rollerSpeeds.algaeOuttake;
            SetRollers(animationRollers, speed, rollerAxis);
        }

        private void StopAllRollers()
        {
            SetRollers(animationRollers, 0f, rollerAxis);
        }

        private void SetRollers(GenericAnimationJoint[] rollers, float speed, JointAxis axis)
        {
            if (rollers == null) return;
            foreach (var roller in rollers)
            {
                if (roller != null) roller.VelocityRoller(speed).useAxis(axis);
            }
        }

        private Vector3 CoralReleaseForce(ReefscapeSetpoints lastSetpoint) => lastSetpoint switch
        {
            ReefscapeSetpoints.L1 => coralL1ReleaseForce,
            ReefscapeSetpoints.L4 => coralL4ReleaseForce,
            _ => coralL23ReleaseForce,
        };

        private Vector3 AlgaeReleaseForce(ReefscapeSetpoints lastSetpoint) => lastSetpoint switch
        {
            ReefscapeSetpoints.Processor => algaeProcessorReleaseForce,
            _ => algaeReleaseForce,
        };

        // Elevador y pivot dentro de tolerancia de la pose indicada (feedback real, no tiempo fijo).
        private bool ArmAndElevatorReached(HARSetpoint pose, float heightTolerance)
        {
            if (pose == null) return false;
            return Mathf.Abs(elevator.GetElevatorHeight() - pose.elevatorHeight) <= heightTolerance
                   && PivotReached(pose.pivotAngle);
        }

        private bool ElevatorReached(float height)
        {
            return Mathf.Abs(elevator.GetElevatorHeight() - height) <= elevatorTolerance;
        }

        // El target del joint va con flipDirection(), así que el ángulo medido está en signo contrario.
        // Pivot llegó a la pose Y ya está detenido (no basta con estar cerca mientras todavía gira).
        private bool PivotArrived(float angle, float tolerance)
        {
            float currentPivotAngle = pivotJoint.GetSingleAxisAngle(JointAxis.X);
            bool inPosition = Mathf.Abs(Mathf.DeltaAngle(currentPivotAngle, -angle)) <= tolerance;
            return inPosition && _pivotSpeed <= pivotStillDegPerSec;
        }

        private bool PivotReached(float angle)
        {
            float currentPivotAngle = pivotJoint.GetSingleAxisAngle(JointAxis.X);
            return Mathf.Abs(Mathf.DeltaAngle(currentPivotAngle, -angle)) <= armTolerance;
        }

        // Rodillos de alga: lollipop (Stack), LowAlgae y HighAlgae.
        private static bool IsAlgaeRollerSetpoint(ReefscapeSetpoints setpoint)
        {
            return setpoint is ReefscapeSetpoints.Stack or ReefscapeSetpoints.LowAlgae or ReefscapeSetpoints.HighAlgae;
        }

        // Orden de movimiento según la transición. null = los dos ejes a la vez.
        private ArmMember[] GetMoveOrder(ReefscapeSetpoints setpoint)
        {
            // Subir a L4: primero el elevador, luego el pivot.
            if (setpoint == ReefscapeSetpoints.L4 && _fromSetpoint != ReefscapeSetpoints.L4)
                return ElevatorThenPivot;

            // Salir de L4: primero gira el pivot, luego baja el elevador.
            if (_fromSetpoint == ReefscapeSetpoints.L4 && setpoint != ReefscapeSetpoints.L4)
                return PivotThenElevator;

            // Lollipop desde Stow o piso coral: primero el pivot, luego el elevador (como Tecdroid).
            if (setpoint == ReefscapeSetpoints.Stack &&
                _fromSetpoint is ReefscapeSetpoints.Stow or ReefscapeSetpoints.Intake)
                return PivotThenElevator;

            return null;
        }

        private void SetSetpoint(HARSetpoint setpoint)
        {
            if (setpoint == null) return;

            // Se llama cada FixedUpdate: no reiniciar una secuencia si el setpoint no cambió.
            if (setpoint == _goalSetpoint) return;
            HARSetpoint previousGoal = _goalSetpoint;
            _goalSetpoint = setpoint;

            if (_sequence != null)
            {
                StopCoroutine(_sequence);
                _sequence = null;
            }

            // Regreso de algaeStow o Processor a Stow/Intake: primero el pivot, luego el elevador
            // (el elevador baja de 5 a 0 y aplastaría el pivot).
            bool returningFromAlgae = (previousGoal == algaeStow || previousGoal == processor)
                                      && (setpoint == stow || setpoint == intake);
            // De algaeStow o Processor a L4 pasa por stow: el pivot se endereza en el centro y luego sube a L4.
            bool viaStow = setpoint == l4 && (previousGoal == algaeStow || previousGoal == processor);

            // De algaeStow a L1/L2/L3: primero el pivot, luego el elevador.
            bool algaeToCoral = previousGoal == algaeStow && IsCoralLevel(setpoint);

            var order = returningFromAlgae || algaeToCoral ? PivotThenElevator : GetMoveOrder(_trackedSetpoint);
            if (order == null && !viaStow)
            {
                _targetElevatorHeight = setpoint.elevatorHeight;
                _targetPivotAngle = setpoint.pivotAngle;
                return;
            }

            _sequence = StartCoroutine(RunTransition(previousGoal, setpoint, order, viaStow));
        }

        private IEnumerator RunTransition(HARSetpoint from, HARSetpoint goal, ArmMember[] order, bool viaStow)
        {
            if (viaStow)
            {
                // Paso 1: solo el pivot a stow (el elevador no se mueve en este paso).
                // Paso 1: solo el pivot a stow, sin delay. El elevador no espera.
                yield return MoveInOrder(PivotOnly, stow, 0f);

                // Paso 2: el elevador sube a L4 de inmediato. El delay toCoral cuenta desde que el pivot llegó
                // a stow y solo retrasa el giro del pivot a L4 (que también espera a que llegue el elevador).
                _targetElevatorHeight = goal.elevatorHeight;
                float elapsed = 0f;
                while ((elapsed < settleDelayToCoral || !ElevatorReached(goal.elevatorHeight)) && elapsed < pivotSequenceTimeout)
                {
                    elapsed += Time.fixedDeltaTime;
                    yield return new WaitForFixedUpdate();
                }

                _targetPivotAngle = goal.pivotAngle;
                yield return StartCoroutine(WaitForArrival(() => PivotArrived(goal.pivotAngle, sequenceArmTolerance), pivotSequenceTimeout));
            }
            else
            {
                yield return MoveInOrder(order, goal, SettleDelayFor(from, goal));
            }

            _sequence = null;
        }

        // Delay entre ejes según la transición: de coral a Stow, de Stow a coral, o el general.
        private float SettleDelayFor(HARSetpoint from, HARSetpoint to)
        {
            if (IsCoralLevel(from) && to == stow) return settleDelayFromCoral;
            if (from == stow && IsCoralLevel(to)) return settleDelayToCoral;
            return settleDelay;
        }

        private bool IsCoralLevel(HARSetpoint pose)
        {
            return pose != null && (pose == l1 || pose == l2 || pose == l3 || pose == l4);
        }

        private IEnumerator MoveInOrder(ArmMember[] order, HARSetpoint goal, float delay)
        {
            foreach (var member in order)
            {
                if (member == ArmMember.Elevator)
                {
                    _targetElevatorHeight = goal.elevatorHeight;
                    yield return StartCoroutine(WaitForArrival(() => ElevatorReached(goal.elevatorHeight), sequenceTimeout));
                }
                else
                {
                    _targetPivotAngle = goal.pivotAngle;
                    yield return StartCoroutine(WaitForArrival(() => PivotArrived(goal.pivotAngle, sequenceArmTolerance), pivotSequenceTimeout));
                }

                if (delay > 0f) yield return new WaitForSeconds(delay);
            }

        }

        private IEnumerator WaitForArrival(Func<bool> reached, float timeout)
        {
            float elapsed = 0f;
            while (!reached() && elapsed < timeout)
            {
                elapsed += Time.fixedDeltaTime;
                yield return new WaitForFixedUpdate();
            }
        }
    }
}