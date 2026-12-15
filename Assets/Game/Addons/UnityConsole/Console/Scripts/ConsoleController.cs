using UnityEngine;
using System;
using System.Linq;
using System.Collections.Generic;


namespace Wenzil.Console
{
    /// <summary>
    /// The behavior of the console.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(ConsoleController))]
    public class ConsoleController : MonoBehaviour
    {
        private const int inputHistoryCapacity = 20;

        public ConsoleUI ui;
        public KeyCode toggleKey = KeyCode.BackQuote;
        public bool closeOnEscape = false;
        public string AwakeMessage = "Type Help for list of commands and Help <command> for more details on a specific command";

        private ConsoleInputHistory inputHistory = new ConsoleInputHistory(inputHistoryCapacity);

        void Awake()
        {
            /* This instantiation causes a bug when Unity rebuilds the project while in play mode
               Solution: move it to class level initialization, and make inputHistoryCapacity a const */
            // inputHistory = new ConsoleInputHistory(inputHistoryCapacity);
        }

        void Start()
        {
            DaggerfallWorkshop.Game.InputManager.OnSavedKeyBinds += GetConsoleKeyBind;
        }

        void OnEnable()
        {
            DaggerfallWorkshop.Game.InputManager.OnLoadedKeyBinds += GetConsoleKeyBind;
            Console.OnConsoleLog += ui.AddNewOutputLine;
            ui.onSubmitCommand += ExecuteCommand;
            ui.onClearConsole += inputHistory.Clear;
            ui.AddNewOutputLine(AwakeMessage);
        }

        void OnDisable()
        {
            DaggerfallWorkshop.Game.InputManager.OnLoadedKeyBinds -= GetConsoleKeyBind;
            Console.OnConsoleLog -= ui.AddNewOutputLine;
            ui.onSubmitCommand -= ExecuteCommand;
            ui.onClearConsole -= inputHistory.Clear;
        }

        void Update()
        {
            if (global::OptionsMultiplayer.ClientConsoleCommandsBlocked)
            {
                // Block commands during negotiation. Restore cheat state only once
                // the policy for this connection explicitly denies console commands.
                if (global::OptionsMultiplayer.ClientConsoleCheatResetRequired)
                    ResetClientConsoleCheats();
                else
                    resetPlayer = null;
                // If the host disables commands while the console is open,
                // close via ToggleConsole so DFU restores the pause state.
                if (ui != null && ui.isConsoleOpen) ui.ToggleConsole(true);
                return;
            }
            resetPlayer = null;
            if (DaggerfallWorkshop.Game.InputManager.Instance.GetKeyDown(toggleKey))
                ui.ToggleConsole();
            else if (DaggerfallWorkshop.Game.InputManager.Instance.GetBackButtonDown() && closeOnEscape)
                ui.CloseConsole();
            else if (Input.GetKeyDown(KeyCode.UpArrow))
                NavigateInputHistory(true);
            else if (Input.GetKeyDown(KeyCode.DownArrow))
                NavigateInputHistory(false);
        }

        private static GameObject resetPlayer;

        private static void ResetClientConsoleCheats()
        {
            // Never create a GameManager in the setup scene (there is no Player there).
            if (!DaggerfallWorkshop.Game.GameManager.HasInstance) return;
            if (!resetPlayer || !resetPlayer.activeInHierarchy)
                resetPlayer = GameObject.FindGameObjectWithTag("Player");
            if (!resetPlayer) return;
            var game = DaggerfallWorkshop.Game.GameManager.Instance;
            var entity = game.PlayerEntity;
            if (entity == null) return;

            // Restore only console-recorded values and speed modifier IDs.
            ConsoleCheatState.RestoreAll();
            var speed = resetPlayer.GetComponent<DaggerfallWorkshop.Game.PlayerSpeedChanger>();
            if (speed) speed.RestoreConsoleSpeedMods();

            // These original cheat flags are continuously checked, including after loads.
            if (game.DisableAI) game.DisableAI = false;
            if (entity.GodMode) entity.GodMode = false;
            if (entity.NoTargetMode) entity.NoTargetMode = false;

            bool wasNoClip = entity.NoClipMode;
            if (wasNoClip)
            {
                entity.NoClipMode = false;
                var controller = resetPlayer.GetComponent<CharacterController>();
                if (controller) controller.gameObject.layer = LayerMask.NameToLayer("Player");
            }

            var levitate = resetPlayer.GetComponent<DaggerfallWorkshop.Game.LevitateMotor>();
            if (levitate && (wasNoClip || levitate.HasConsoleLevitation))
            {
                var effects = resetPlayer.GetComponent<DaggerfallWorkshop.Game.MagicAndEffects.EntityEffectManager>();
                bool hasSpell = effects && effects.FindIncumbentEffect<DaggerfallWorkshop.Game.MagicAndEffects.MagicEffects.Levitate>() != null;
                levitate.RestoreConsoleLevitation(wasNoClip, hasSpell);
            }
        }

        private void NavigateInputHistory(bool up)
        {
            string navigatedToInput = inputHistory.Navigate(up);
            ui.SetInputText(navigatedToInput);
        }

        private void ExecuteCommand(string input)
        {
            if (global::OptionsMultiplayer.ClientConsoleCommandsBlocked)
            {
                Console.Log("Console commands are disabled by the host.");
                return;
            }
            string[] parts = input.Split(' ');
            string command = parts[0];
            string[] args = parts.Skip(1).ToArray();

            Console.Log("> " + input);
            Console.Log(ConsoleCommandsDatabase.ExecuteCommand(command, args));
            inputHistory.AddNewInputEntry(input);
        }


        public void GetConsoleKeyBind()
        {
            toggleKey = DaggerfallWorkshop.Game.InputManager.Instance.GetBinding(DaggerfallWorkshop.Game.InputManager.Actions.ToggleConsole);
            if (toggleKey == KeyCode.None)
                toggleKey = KeyCode.BackQuote;
        }



    }
}
