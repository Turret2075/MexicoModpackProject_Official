using Games.Rebuilt.Components;
using Games.Rebuilt.Robots;
using MoSimCore.Enums;
using MoSimLib;
using RobotFramework.Components;
using RobotFramework.Controllers.PidSystems;
using RobotFramework.Enums;
using UnityEngine;

public class ABTOMAT : RebuiltRobotBase
{
    // Intake: pivote y rodillos de Botbusters (otra base), con special de colapso (RobotSpecial2) y agitación.
    // Shooter y hood: Cerbotics (aim controller, latch de listo, RobotSpecial2 invierte el feed).
    // Feeder: floor y latch de Cerbotics.
    // Uptake: frontal y trasero de Lambot, espejeados (mismo RPM, sentido contrario).
    // Sin hopper, sin climber, sin torreta.

    [Header("Joints")]
    [SerializeField] private GenericJoint intakePivot;
    [SerializeField] private GenericJoint hoodPivot;

    [Header("Rollers")]
    [SerializeField] private RollerGroup intakeRollers;
    [Tooltip("Rodillos del shooter (drum).")]
    [SerializeField] private RollerGroup drumRollers;
    [SerializeField] private RollerGroup hoodRollers;
    [Tooltip("Uptake frontal. Empuja el fuel hacia el shooter.")]
    [SerializeField] private RollerGroup uptakeFront;
    [Tooltip("Uptake trasero. Gira a la misma velocidad que el frontal pero en sentido contrario.")]
    [SerializeField] private RollerGroup uptakeBack;
    [SerializeField] private RollerGroup floorRollers;

    [Header("PIDS")]
    [SerializeField] private PidConstants intakePidConstants;
    [SerializeField] private PidConstants hoodPidConstants;
    [SerializeField] private PidConstants hoodShootingPidConstants;

    [Header("Alliance Zone Interpolation")]
    [SerializeField] private RebuiltInterpolation allianceZoneFlywheelInterpolation;
    [SerializeField] private RebuiltInterpolation allianceZoneHoodInterpolation;

    [Header("Pass Zone Interpolation")]
    [SerializeField] private RebuiltInterpolation passZoneFlywheelInterpolation;
    [SerializeField] private RebuiltInterpolation passZoneHoodInterpolation;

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

    [Header("Agitación del intake (shuffle del ShootCmd real)")]
    [Tooltip("Ángulo A de la agitación. Ajustar en el Inspector.")]
    [SerializeField] private float intakeAgitationAngleA;
    [Tooltip("Ángulo B de la agitación. Ajustar en el Inspector.")]
    [SerializeField] private float intakeAgitationAngleB;
    [Tooltip("Segundos disparando antes de empezar a agitar (real: 0.4 s).")]
    [SerializeField, Min(0f)] private float intakeAgitateDelay = 0.4f;
    [Tooltip("PID Max del intake mientras agita. Bajarlo hace la agitación más lenta.")]
    [SerializeField, Min(0.01f)] private float intakeAgitateMax = 1f;
    [Tooltip("Pausa en cada extremo (A y B) antes de regresar. El real espera 0.1 s en B.")]
    [SerializeField, Min(0f)] private float intakeAgitateDwell = 0.1f;

    [Header("Shooter Values")]
    [SerializeField] private float uptakeRpm = 2000f;
    [SerializeField] private float floorRpm = 2000f;
    [Tooltip("Error máximo de yaw del auto-aim en grados antes de que el feed pueda correr.")]
    [SerializeField] private float aimTolerance = 2f;
    [Tooltip("Error máximo del hood en grados antes de que el feed pueda correr.")]
    [SerializeField, Min(0f)] private float hoodAngleTolerance = 0.5f;
    [Tooltip("Tiempo que todas las condiciones de listo deben mantenerse antes de alimentar.")]
    [SerializeField, Min(0f)] private float feedReadyDebounceTime = 0.06f;
    [SerializeField] private Vector2 hoodAngleLimits = new(0f, 35f);
    [SerializeField] private float manualShotRpm = 2000f;
    [SerializeField] private float manualHoodAngle = 25f;
    [SerializeField, Min(0.01f)] private float hoodRpmReduction = 1.5f;
    [SerializeField] private float stopShooterRpm = -1000f;

    [Header("Shoot On The Move")]
    [SerializeField] private SOTMSettings sotmSettings;
    [Tooltip("Drive speed multiplier while shooting. 1 = no slowdown.")]
    [SerializeField, Range(0f, 1f)] private float shootingDriveMultiplier = 0.8f;

    // Estado en runtime.
    private float targetIntakeAngle;
    private float targetHoodAngle;
    private bool intakeDeployed;
    private bool intakeCollapsed;
    private float shotTimer;
    private bool intakeAgitatingToB;
    private float intakePidDefaultMax;
    private float agitateDwellTimer;
    private bool shootingNow;
    private bool feedLatched;
    private float feedReadyTimer;
    private RebuiltAutoAimController aim;
    private Rigidbody robotRigidbody;

    protected override void Init()
    {
        intakePivot.SetPid(intakePidConstants);
        intakePidDefaultMax = intakePidConstants.Max;
        hoodPivot.SetPid(hoodPidConstants);

        allianceZoneFlywheelInterpolation.Initialize(this);
        allianceZoneHoodInterpolation.Initialize(this);
        passZoneFlywheelInterpolation.Initialize(this);
        passZoneHoodInterpolation.Initialize(this);

        targetIntakeAngle = intakeStowAngle;
        targetHoodAngle = 0f;
        intakeDeployed = false;
        intakeCollapsed = false;
        shootingNow = false;
        feedLatched = false;
        feedReadyTimer = 0f;
        ResetAgitation();

        if (!TryGetComponent(out aim))
        {
            Debug.LogError($"{nameof(ABTOMAT)} requires a {nameof(RebuiltAutoAimController)}.", this);
        }

        robotRigidbody = GetComponent<Rigidbody>();

        // Shooter va antes que Intake: el intake necesita saber si el robot está disparando.
        Scheduler.AddSubsystems(HandleAutoAim, Shooter, Intake);
        Scheduler.AddProtectedSystem(UpdateJoints, UpdateDriveSpeed);
        Scheduler.AddLateRecursive(UpdatePids);
    }

    private void UpdatePids()
    {
        intakePivot.UpdatePid(intakePidConstants);
        hoodPivot.UpdatePid(WantsToShoot() && HoodAtAngle() ? hoodShootingPidConstants : hoodPidConstants);
    }

    // Intake de Botbusters: pivote que baja sin agitación base, special colapsa, agitación al disparar.
    private void Intake()
    {
        // Robot special 2 en hold: el intake se colapsa. Presionar intake lo saca.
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

        // Agitación: solo mientras dispara con el intake desplegado.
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

    // Agitación igual que ShootCmd real: sin presionar intake y después de intakeAgitateDelay,
    // alterna el pivote entre el ángulo A y el B cada vez que llega al actual.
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
            // Pausa en el extremo antes de cambiar de lado.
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
            allianceZoneFlywheelInterpolation.SetDefaultMap(DefaultMap.Hub);
            allianceZoneHoodInterpolation.SetDefaultMap(DefaultMap.Hub);
            ApplyTimeOfFlightToInterpolation(allianceZoneFlywheelInterpolation, allianceZoneHoodInterpolation);
        }
    }

    // Shooter y hood de Cerbotics, con el feeder de Cerbotics.
    private void Shooter()
    {
        shootingNow = WantsToShoot();

        if (!shootingNow)
        {
            StopShooter();
            targetHoodAngle = 0f;
            return;
        }

        if (ManualShoot)
        {
            drumRollers.SetRpm(manualShotRpm);
            hoodRollers.SetRpm(GetHoodRpm(manualShotRpm));
            targetHoodAngle = manualHoodAngle;
            UpdateFeedLatch();
            SetFeedRollers(feedLatched);
            return;
        }

        SetInterpolationTarget();

        RebuiltInterpolation flywheelInterpolation = GetActiveFlywheelInterpolation();
        RebuiltInterpolation hoodInterpolation = GetActiveHoodInterpolation();
        float shooterSpeed = flywheelInterpolation.Interpolate();
        float shooterAngle = hoodInterpolation.Interpolate();

        drumRollers.SetRpm(shooterSpeed);
        hoodRollers.SetRpm(GetHoodRpm(shooterSpeed));
        targetHoodAngle = Mathf.Clamp(shooterAngle, hoodAngleLimits.x, hoodAngleLimits.y);

        UpdateFeedLatch();
        SetFeedRollers(feedLatched);
    }

    // Latch del feeder de Cerbotics: las condiciones de listo deben mantenerse feedReadyDebounceTime.
    private void UpdateFeedLatch()
    {
        if (feedLatched)
        {
            return;
        }

        if (CanRunFeed())
        {
            feedReadyTimer += Time.fixedDeltaTime;

            if (feedReadyTimer >= feedReadyDebounceTime)
            {
                feedLatched = true;
            }

            return;
        }

        feedReadyTimer = 0f;
    }

    // Feeder de Cerbotics. Uptake frontal y trasero espejeados como Lambot.
    // RobotSpecial2 invierte el feed (uptake a la mitad, floor completo) sin importar el disparo.
    private void SetFeedRollers(bool feeding)
    {
        if (RobotSpecial2)
        {
            SetUptake(-uptakeRpm / 2f);
            floorRollers.SetRpm(-floorRpm);
        }
        else if (feeding)
        {
            SetUptake(uptakeRpm);
            floorRollers.SetRpm(floorRpm);
        }
        else
        {
            SetUptake(-uptakeRpm);
            floorRollers.Stop();
        }
    }

    // El frontal gira a +rpm y el trasero a -rpm.
    private void SetUptake(float frontRpm)
    {
        uptakeFront.SetRpm(frontRpm);
        if (uptakeBack != null)
        {
            uptakeBack.SetRpm(-frontRpm);
        }
    }

    private void SetInterpolationTarget()
    {
        if (IsPassShot())
        {
            passZoneFlywheelInterpolation.SetPassMapClosest();
            passZoneHoodInterpolation.SetPassMapClosest();
            ApplyTimeOfFlightToInterpolation(passZoneFlywheelInterpolation, passZoneHoodInterpolation);
            return;
        }

        allianceZoneFlywheelInterpolation.SetDefaultMap(DefaultMap.Hub);
        allianceZoneHoodInterpolation.SetDefaultMap(DefaultMap.Hub);
        ApplyTimeOfFlightToInterpolation(allianceZoneFlywheelInterpolation, allianceZoneHoodInterpolation);
    }

    private RebuiltInterpolation GetActiveFlywheelInterpolation()
    {
        return IsPassShot() ? passZoneFlywheelInterpolation : allianceZoneFlywheelInterpolation;
    }

    private RebuiltInterpolation GetActiveHoodInterpolation()
    {
        return IsPassShot() ? passZoneHoodInterpolation : allianceZoneHoodInterpolation;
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

    private void UpdateJoints()
    {
        intakePivot.SetTargetAngle(targetIntakeAngle).withAxis(JointAxis.X).useCustomStartingOffset(0);
        hoodPivot.SetTargetAngle(targetHoodAngle).withAxis(JointAxis.X);
        hoodPivot.freeAngularAxis(JointAxis.X);
    }

    private void UpdateDriveSpeed()
    {
        if (DriveController == null)
        {
            return;
        }

        DriveController.SetDriveMp(WantsToShoot() ? shootingDriveMultiplier : 1f);
    }

    private bool WantsToShoot()
    {
        return OuttakeAction || AutoPass || ManualShoot;
    }

    private bool IsPassShot()
    {
        return AutoPass || (OuttakeAction && !InAllianceZone());
    }

    private bool CanRunFeed()
    {
        return ShooterAligned() && drumRollers.AtSpeed() && hoodRollers.AtSpeed() && HoodAtAngle();
    }

    private bool HoodAtAngle()
    {
        return Mathf.Abs(Mathf.DeltaAngle(hoodPivot.GetAngle(), targetHoodAngle)) <= hoodAngleTolerance;
    }

    private bool ShooterAligned()
    {
        if (ManualShoot)
        {
            return true;
        }

        if (aim == null)
        {
            return false;
        }

        return Mathf.Abs(aim.GetRotationError()) <= aimTolerance;
    }

    private void StopShooter()
    {
        feedLatched = false;
        feedReadyTimer = 0f;
        drumRollers.SetRpm(stopShooterRpm);
        hoodRollers.SetRpm(stopShooterRpm);
        SetFeedRollers(false);
    }

    private float GetHoodRpm(float shooterRpm)
    {
        return shooterRpm / hoodRpmReduction;
    }
}
