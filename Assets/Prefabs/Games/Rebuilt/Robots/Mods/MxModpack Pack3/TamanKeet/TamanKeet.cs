using Games.Rebuilt.Components;
using Games.Rebuilt.Robots;
using MoSimLib;
using RobotFramework.Components;
using RobotFramework.Controllers.PidSystems;
using RobotFramework.Enums;
using UnityEngine;

// Intake: Botbusters (pivote con agitación, collapse con RobotSpecial2, rodillo en idle).
// Indexer, uptake, hood y shooter: WCP Competitive Concept.
// Interpolaciones y lógica de zonas / feed latch: VOLTEC (alliance y neutral/pass).
// Sin climber.
public class TamanKeet : RebuiltRobotBase
{
    [Header("Joints")]
    [SerializeField] private GenericJoint intakePivot;
    [SerializeField] private GenericJoint hoodPivot;

    [Header("Rollers")]
    [SerializeField] private RollerGroup intakeRollers;
    [Tooltip("Indexer (CC).")]
    [SerializeField] private RollerGroup indexerRollers;
    [Tooltip("Uptake / feeder (CC).")]
    [SerializeField] private RollerGroup uptakeRollers;
    [SerializeField] private RollerGroup shooterRollers;

    [Header("Hood Rollers (opcional)")]
    [Tooltip("Solo se usa si Enable Hood Rollers está activado. Puede quedar vacío si no lo usas.")]
    [SerializeField] private RollerGroup hoodRollers;

    [Header("PIDS")]
    [SerializeField] private PidConstants intakePidConstants;
    [SerializeField] private PidConstants hoodPidConstants;

    [Header("Alliance Zone Interpolation")]
    [SerializeField] private RebuiltInterpolation allianceZoneFlywheelInterpolation;
    [SerializeField] private RebuiltInterpolation allianceZoneHoodInterpolation;

    [Header("Neutral Zone Interpolation (pases)")]
    [SerializeField] private RebuiltInterpolation neutralZoneFlywheelInterpolation;
    [SerializeField] private RebuiltInterpolation neutralZoneHoodInterpolation;

    [Header("Intake Values")]
    [Tooltip("Ángulo del pivote con el intake abajo. Stow = 0.")]
    [SerializeField] private float intakeDeployedAngle = 136f;
    [SerializeField] private float intakeStowAngle = 0f;
    [Tooltip("Ángulo del pivote cuando el robot special colapsa el intake.")]
    [SerializeField] private float intakeCollapsedAngle = 0f;
    [SerializeField] private float intakeRpm = 2000f;
    [Tooltip("Velocidad del intake mientras dispara.")]
    [SerializeField] private float intakeShootingRpm = 1500f;
    [Tooltip("Con el intake desplegado y sin botón, el rodillo corre a intakeRpm / este valor.")]
    [SerializeField, Min(0.01f)] private float intakeIdleDivisor = 5f;

    [Header("Agitación del intake (Botbusters)")]
    [Tooltip("Botbusters real: 0.6 rad = 34.4°. Si A y B son iguales, no agita.")]
    [SerializeField] private float intakeAgitationAngleA = 34.4f;
    [Tooltip("Botbusters real: 0.92 rad = 52.7°.")]
    [SerializeField] private float intakeAgitationAngleB = 52.7f;
    [Tooltip("Segundos disparando antes de empezar a agitar.")]
    [SerializeField, Min(0f)] private float intakeAgitateDelay = 0.4f;
    [SerializeField, Min(0.01f)] private float intakeAgitateMax = 1f;
    [SerializeField, Min(0f)] private float intakeAgitateDwell = 0.1f;

    [Header("Indexer / Uptake Values")]
    [Tooltip("Indexer (CC usa -1500 en el roller).")]
    [SerializeField] private float indexerRpm = -1500f;
    [Tooltip("Uptake = shooter RPM x esta relación (CC usa 2.3).")]
    [SerializeField] private float uptakeRatio = 2.3f;
    [Tooltip("Rampa de 0 a velocidad completa al empezar a alimentar.")]
    [SerializeField, Min(0f)] private float feedRampTime = 0.25f;
    [Tooltip("Reversa del uptake al dejar de alimentar. 0 = apagado.")]
    [SerializeField, Min(0f)] private float uptakeBackoffRpm = 15f;

    [Header("Hood Roller Values")]
    [Tooltip("Activa los rodillos del hood. Si está apagado, no se tocan ni se esperan para alimentar.")]
    [SerializeField] private bool enableHoodRollers = false;
    [Tooltip("RPM del hood = RPM del shooter / esta reducción (igual que RolloutOG).")]
    [SerializeField, Min(0.01f)] private float hoodRpmReduction = 1.5f;

    [Header("Shooter Values")]
    [SerializeField] private float manualShotRpm = 2400f;
    [SerializeField] private float manualHoodAngle = 20f;
    [Tooltip("Máximo error de alineación en grados antes de alimentar.")]
    [SerializeField, Min(0f)] private float aimTolerance = 2f;
    [SerializeField, Min(0f)] private float hoodAngleTolerance = 0.5f;
    [Tooltip("Tiempo que las condiciones de disparo deben cumplirse antes de alimentar.")]
    [SerializeField, Min(0f)] private float feedReadyDebounceTime = 0.06f;
    [Tooltip("Tiempo para que el shooter se estabilice antes del primer alimentado.")]
    [SerializeField, Min(0f)] private float shooterSpinUpSettleTime = 0.3f;
    [SerializeField] private Vector2 hoodAngleLimits = new(0f, 35f);

    [Header("Trench Avoidance")]
    [SerializeField] private Transform[] shooterCorners;

    [Header("Shoot On The Move")]
    [SerializeField] private SOTMSettings sotmSettings;

    [Header("Debug")]
    [SerializeField] private float aimErrorDebug;
    [SerializeField] private bool alignedToShootDebug;

    private float targetIntakeAngle;
    private float targetHoodAngle;
    private bool intakeDeployed;
    private bool intakeCollapsed;
    private bool intakeAgitatingToB;
    private float agitateDwellTimer;
    private float shotTimer;
    private float intakePidDefaultMax;

    private bool shootingNow;
    private bool feedLatched;
    private float feedReadyTimer;
    private float feedRamp;

    private RebuiltAutoAimController aim;
    private Rigidbody robotRigidbody;

    protected override void Init()
    {
        intakePivot.SetPid(intakePidConstants);
        intakePidDefaultMax = intakePidConstants.Max;
        hoodPivot.SetPid(hoodPidConstants);

        allianceZoneFlywheelInterpolation.Initialize(this);
        allianceZoneHoodInterpolation.Initialize(this);
        neutralZoneFlywheelInterpolation.Initialize(this);
        neutralZoneHoodInterpolation.Initialize(this);

        targetIntakeAngle = intakeStowAngle;
        targetHoodAngle = 0f;
        intakeDeployed = false;
        shootingNow = false;
        feedLatched = false;
        feedReadyTimer = 0f;
        feedRamp = 0f;

        if (!TryGetComponent(out aim))
        {
            Debug.LogError($"{nameof(TamanKeet)} requires a {nameof(RebuiltAutoAimController)}.", this);
        }

        robotRigidbody = GetComponent<Rigidbody>();

        Scheduler.AddSubsystems(HandleAutoAim, Shooter, Intake);
        Scheduler.AddProtectedSystem(UpdateJoints, UpdateDriveSpeed);
        Scheduler.AddLateRecursive(UpdatePids);
    }

    private void UpdatePids()
    {
        intakePivot.UpdatePid(intakePidConstants);
        hoodPivot.UpdatePid(hoodPidConstants);
    }

    // ---------- Intake (Botbusters) ----------
    private void Intake()
    {
        intakeCollapsed = RobotSpecial2 && !IntakeAction;

        if (IntakeAction)
        {
            intakeDeployed = true;
        }

        if (intakeCollapsed)
        {
            intakeDeployed = false;
            targetIntakeAngle = intakeCollapsedAngle;
            intakeRollers.Stop();
            ResetAgitation();
            return;
        }

        targetIntakeAngle = intakeDeployed ? intakeDeployedAngle : intakeStowAngle;

        if (shootingNow && intakeDeployed)
        {
            UpdateAgitation();
        }
        else
        {
            ResetAgitation();
        }

        if (!intakeDeployed)
        {
            intakeRollers.Stop();
        }
        else if (IntakeAction)
        {
            intakeRollers.SetRpm(intakeRpm);
        }
        else if (shootingNow)
        {
            intakeRollers.SetRpm(intakeShootingRpm);
        }
        else
        {
            intakeRollers.SetRpm(intakeRpm / intakeIdleDivisor);
        }
    }

    // Alterna el pivote entre el ángulo A y B mientras dispara, después de intakeAgitateDelay.
    private void UpdateAgitation()
    {
        shotTimer += Time.fixedDeltaTime;

        if (IntakeAction || shotTimer < intakeAgitateDelay)
        {
            intakePidConstants.Max = intakePidDefaultMax;
            agitateDwellTimer = 0f;
            return;
        }

        intakePidConstants.Max = intakeAgitateMax;

        float goal = intakeAgitatingToB ? intakeAgitationAngleB : intakeAgitationAngleA;
        if (Mathf.Abs(Mathf.DeltaAngle(intakePivot.GetAngle(), goal)) <= 2f)
        {
            agitateDwellTimer += Time.fixedDeltaTime;
            if (agitateDwellTimer >= intakeAgitateDwell)
            {
                intakeAgitatingToB = !intakeAgitatingToB;
                agitateDwellTimer = 0f;
            }
        }
        else
        {
            agitateDwellTimer = 0f;
        }

        targetIntakeAngle = intakeAgitatingToB ? intakeAgitationAngleB : intakeAgitationAngleA;
    }

    private void ResetAgitation()
    {
        shotTimer = 0f;
        intakeAgitatingToB = false;
        agitateDwellTimer = 0f;
        intakePidConstants.Max = intakePidDefaultMax;
    }

    // ---------- Zonas / auto-aim (VOLTEC) ----------
    private void HandleAutoAim()
    {
        if (aim == null)
        {
            return;
        }

        if (OuttakeAction && InAllianceZone())
        {
            aim.SetDefaultMap(DefaultMap.Hub);
            aim.SetCustomTarget(GetTimeOfFlightTarget(aim.GetCurrentTarget()));
            aim.Aim();
        }
        else if (IsPassShot())
        {
            aim.SetPassMapClosest();
            aim.SetCustomTarget(GetTimeOfFlightTarget(aim.GetCurrentTarget()));
            aim.Aim();
        }
        else
        {
            aim.SetDefaultMap(DefaultMap.Hub);
            aim.SetCustomTarget(GetTimeOfFlightTarget(aim.GetCurrentTarget()));
        }
    }

    // ---------- Shooter / indexer / uptake / hood (CC + gating de VOLTEC) ----------
    private void Shooter()
    {
        if (!WantsToShoot())
        {
            shootingNow = false;
            StopShooter();
            targetHoodAngle = 0f;
            return;
        }

        shootingNow = true;

        float shooterSpeed;

        if (ManualShoot)
        {
            shooterSpeed = manualShotRpm;
            targetHoodAngle = manualHoodAngle;
        }
        else
        {
            SetInterpolationTarget();
            shooterSpeed = GetActiveFlywheelInterpolation().Interpolate();
            targetHoodAngle = GetActiveHoodInterpolation().Interpolate();
        }

        targetHoodAngle = Mathf.Clamp(targetHoodAngle, hoodAngleLimits.x, hoodAngleLimits.y);

        shooterRollers.SetRpm(shooterSpeed);
        SetHoodRollers(shooterSpeed);
        SetFeed(FeedReady(), shooterSpeed);
    }

    // Latch: una vez listo el tiro, el feed se queda activo hasta parar el shooter.
    private bool FeedReady()
    {
        if (feedLatched)
        {
            return true;
        }

        if (!CanRunFeed())
        {
            feedReadyTimer = 0f;
            return false;
        }

        feedReadyTimer += Time.fixedDeltaTime;
        if (feedReadyTimer >= Mathf.Max(feedReadyDebounceTime, shooterSpinUpSettleTime))
        {
            feedLatched = true;
        }

        return feedLatched;
    }

    private void SetFeed(bool feeding, float shooterSpeed)
    {
        float rampStep = feedRampTime > 0f ? Time.fixedDeltaTime / feedRampTime : 1f;
        feedRamp = Mathf.MoveTowards(feedRamp, feeding ? 1f : 0f, rampStep);

        if (feeding)
        {
            indexerRollers.SetRpm(indexerRpm);
            uptakeRollers.SetRpm(shooterSpeed * uptakeRatio * feedRamp);
        }
        else
        {
            indexerRollers.Stop();
            uptakeRollers.SetRpm(-uptakeBackoffRpm);
        }
    }

    private void StopShooter()
    {
        feedLatched = false;
        feedReadyTimer = 0f;
        feedRamp = 0f;
        shooterRollers.SetRpm(0f);
        SetHoodRollers(0f);
        SetFeed(false, 0f);
    }

    // Igual que RolloutOG: rpm del hood = rpm del shooter / reducción.
    // Si el checkbox está apagado o no hay RollerGroup asignado, no hace nada.
    private void SetHoodRollers(float shooterSpeed)
    {
        if (!enableHoodRollers || hoodRollers == null)
        {
            return;
        }

        hoodRollers.SetRpm(shooterSpeed / hoodRpmReduction);
    }

    private bool CanRunFeed()
    {
        bool hoodRollersReady = !enableHoodRollers || hoodRollers == null || hoodRollers.AtSpeed();
        return ShooterAligned() && shooterRollers.AtSpeed() && hoodRollersReady && HoodAtAngle();
    }

    public bool ShooterAligned()
    {
        if (ManualShoot)
        {
            alignedToShootDebug = true;
            aimErrorDebug = 0f;
            return true;
        }

        if (aim == null)
        {
            alignedToShootDebug = false;
            aimErrorDebug = 0f;
            return false;
        }

        aimErrorDebug = Mathf.Abs(aim.GetRotationError());
        alignedToShootDebug = aimErrorDebug <= aimTolerance;
        return alignedToShootDebug;
    }

    private bool HoodAtAngle()
    {
        return Mathf.Abs(Mathf.DeltaAngle(hoodPivot.GetAngle(), targetHoodAngle)) <= hoodAngleTolerance;
    }

    // ---------- Interpolaciones (VOLTEC) ----------
    private void SetInterpolationTarget()
    {
        if (IsPassShot())
        {
            neutralZoneFlywheelInterpolation.SetPassMapClosest();
            neutralZoneHoodInterpolation.SetPassMapClosest();
            ApplyTimeOfFlightToInterpolation(
                neutralZoneFlywheelInterpolation,
                neutralZoneHoodInterpolation);
            return;
        }

        allianceZoneFlywheelInterpolation.SetDefaultMap(DefaultMap.Hub);
        allianceZoneHoodInterpolation.SetDefaultMap(DefaultMap.Hub);
        ApplyTimeOfFlightToInterpolation(
            allianceZoneFlywheelInterpolation,
            allianceZoneHoodInterpolation);
    }

    private RebuiltInterpolation GetActiveFlywheelInterpolation()
    {
        return IsPassShot() ? neutralZoneFlywheelInterpolation : allianceZoneFlywheelInterpolation;
    }

    private RebuiltInterpolation GetActiveHoodInterpolation()
    {
        return IsPassShot() ? neutralZoneHoodInterpolation : allianceZoneHoodInterpolation;
    }

    private Vector3 GetTimeOfFlightTarget(Vector3 target)
    {
        if (robotRigidbody == null)
        {
            return target;
        }

        Vector3 fieldVelocity = robotRigidbody.velocity;
        fieldVelocity.y = 0f;
        return target - fieldVelocity * sotmSettings.timeOfFlight;
    }

    private void ApplyTimeOfFlightToInterpolation(
        RebuiltInterpolation flywheelInterpolation,
        RebuiltInterpolation hoodInterpolation)
    {
        Vector3 compensatedTarget = GetTimeOfFlightTarget(flywheelInterpolation.GetCurrentTarget());
        flywheelInterpolation.SetCustomTarget(compensatedTarget);
        hoodInterpolation.SetCustomTarget(compensatedTarget);
    }

    // ---------- Joints / drive ----------
    private void UpdateJoints()
    {
        intakePivot.SetTargetAngle(targetIntakeAngle).withAxis(JointAxis.X).useCustomStartingOffset(0);
        hoodPivot.SetTargetAngle(targetHoodAngle).withAxis(JointAxis.X);
    }

    private void UpdateDriveSpeed()
    {
        if (DriveController == null)
        {
            return;
        }

        DriveController.SetDriveMp(shootingNow ? sotmSettings.shootingDriveMultiplier : 1f);
    }

    private bool WantsToShoot()
    {
        return (OuttakeAction || AutoPass || ManualShoot) && !ShooterUnderTrench();
    }

    private bool IsPassShot()
    {
        return AutoPass || (OuttakeAction && !InAllianceZone());
    }

    private bool ShooterUnderTrench()
    {
        foreach (var corner in shooterCorners)
        {
            if (UnderTrench(corner)) return true;
        }
        return false;
    }
}
