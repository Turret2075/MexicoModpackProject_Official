using System.Collections.Generic;
using Games.Reefscape.Enums;
using Games.Reefscape.GamePieceSystem;
using Games.Reefscape.Robots;
using MoSimCore.BaseClasses.GameManagement;
using MoSimCore.Enums;
using RobotFramework.Controllers.GamePieceSystem;
using UnityEngine;

/*
LEDs de HAR, portados del código real (RobotCode_2025-offSeason, CANdle).
Con los controles activos (piloto Joakin, copiloto Carlos) el robot real solo hace esto:
- Disabled: verde si las cámaras ven un AprilTag, rojo si no (Robot.disabledPeriodic).
- Modo Coral: (255, 127, 80). Modo Algae: (0, 200, 100) (SetCoralMode).
- Al habilitar se queda el color de Disabled hasta que se cambia de modo.
En el sim el color de alga también sale en presets de alga o cargando alga, aunque el modo sea Coral.

Usa los LEDs que ya están en el prefab, por segmentos; todos muestran el mismo color, como el CANdle.
*/

namespace Prefabs.Reefscape.Robots.Mods.MexicoModpack.HarRobot
{
    public class HARLeds : MonoBehaviour
    {
        [Header("Segmentos")]
        [Tooltip("Arrastra cada tira de LEDs del prefab. Se pintan todos los Renderers de sus hijos.")]
        [SerializeField] private GameObject[] ledSegments;
        [Tooltip("Brillo para materiales con el shader LEDs (_Texture2D).")]
        [SerializeField] private float textureIntensity = 20f;
        [Tooltip("Brillo de emisión para otros materiales.")]
        [SerializeField] private float emissionIntensity = 2f;

        [Header("Colores del robot real")]
        [SerializeField] private Color coralModeColor = new Color32(255, 127, 80, 255);
        [SerializeField] private Color algaeModeColor = new Color32(0, 200, 100, 255);
        [SerializeField] private Color targetsVisibleColor = new Color32(0, 255, 0, 255);
        [SerializeField] private Color noTargetsColor = new Color32(255, 0, 0, 255);

        [Header("Comportamiento")]
        [Tooltip("Como el real: al habilitar conserva el color de Disabled hasta cambiar de modo. " +
                 "Apagado: muestra el color del modo desde que se habilita.")]
        [SerializeField] private bool keepDisabledColorUntilModeChange = true;

        private ReefscapeRobotBase _robot;
        private bool _lastAlgae;
        private RobotGamePieceController<ReefscapeGamePiece, ReefscapeGamePieceData>.GamePieceControllerNode _algaeController;
        private Color _color;
        private Color _shownColor = Color.clear;
        private readonly List<Material> _materials = new List<Material>();
        private readonly Dictionary<Color, Texture2D> _textures = new Dictionary<Color, Texture2D>();

        private void Start()
        {
            _robot = GetComponent<ReefscapeRobotBase>();

            if (_robot == null)
            {
                Debug.LogError("HARLeds necesita un ReefscapeRobotBase en el mismo objeto.");
                enabled = false;
                return;
            }

            var pieces = GetComponent<RobotGamePieceController<ReefscapeGamePiece, ReefscapeGamePieceData>>();
            if (pieces != null)
                _algaeController = pieces.GetPieceByName(ReefscapeGamePieceType.Algae.ToString());

            CollectMaterials();
            _lastAlgae = ShowAlgae();
            _color = ModeColor(_lastAlgae);
        }

        private void CollectMaterials()
        {
            if (ledSegments != null)
            {
                foreach (var segment in ledSegments)
                {
                    if (segment == null) continue;
                    foreach (var ledRenderer in segment.GetComponentsInChildren<Renderer>(true))
                        _materials.AddRange(ledRenderer.materials);
                }
            }

            if (_materials.Count == 0)
                Debug.LogWarning("HARLeds: no hay Renderers en ledSegments.");
        }

        private void Show(Color color)
        {
            if (color == _shownColor) return;
            _shownColor = color;

            foreach (var material in _materials)
            {
                if (material.HasProperty("_Texture2D"))
                {
                    // Shader LEDs de MoSim: el color va como textura (igual que LambotLights2025).
                    material.SetFloat("_X", 0f);
                    material.SetFloat("_Y", 0f);
                    material.SetFloat("_intensity", textureIntensity);
                    material.SetTexture("_Texture2D", SolidTexture(color));
                }
                else
                {
                    material.EnableKeyword("_EMISSION");
                    material.SetColor("_BaseColor", color);
                    material.SetColor("_Color", color);
                    material.SetColor("_EmissionColor", color * emissionIntensity);
                }
            }
        }

        private Texture2D SolidTexture(Color color)
        {
            if (_textures.TryGetValue(color, out var texture)) return texture;

            texture = new Texture2D(1, 1) { filterMode = FilterMode.Point };
            texture.SetPixel(0, 0, color);
            texture.Apply();
            _textures[color] = texture;
            return texture;
        }

        private void Update()
        {
            if (BaseGameManager.Instance == null) return;

            bool algae = ShowAlgae();

            if (BaseGameManager.Instance.RobotState == RobotState.Disabled)
            {
                // El sim no tiene cámaras: "ve un tag" se aproxima con "está mirando hacia su reef".
                _robot.CheckFacingReef();
                _color = _robot.FacingReef ? targetsVisibleColor : noTargetsColor;
            }
            else if (algae != _lastAlgae || !keepDisabledColorUntilModeChange)
            {
                _color = ModeColor(algae);
            }

            _lastAlgae = algae;
            Show(_color);
        }

        private bool ShowAlgae()
        {
            if (_robot.CurrentRobotMode == ReefscapeRobotMode.Algae) return true;
            if (_algaeController != null && _algaeController.HasPiece()) return true;

            // L2/L3 sin coral mandan a LowAlgae/HighAlgae sin cambiar de modo.
            return _robot.CurrentSetpoint is ReefscapeSetpoints.LowAlgae or ReefscapeSetpoints.HighAlgae
                or ReefscapeSetpoints.Stack or ReefscapeSetpoints.Processor or ReefscapeSetpoints.Barge;
        }

        private Color ModeColor(bool algae) => algae ? algaeModeColor : coralModeColor;
    }
}