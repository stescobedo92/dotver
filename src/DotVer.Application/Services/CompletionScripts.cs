using DotVer.Domain;

namespace DotVer.Application;

/// <summary>
/// Shell completion scripts. Dynamic values come from `dotver __complete`,
/// whose output is restricted to shell-safe tokens (see CompletionDataService).
/// No script uses eval.
/// </summary>
public static class CompletionScripts
{
    private const string Commands =
        "dashboard home version list ls current explain use local pin default alias unalias ensure sync install scan " +
        "audit outdated upgrade list-remote ls-remote uninstall doctor prune register-root exec each which shell env info tools workloads runtime config infer lock prompt init-ci mirror self-update self-uninstall completions deactivate";

    public static string Render(ShellKind shell) => Render(shell, useOnCd: false);

    public static string Render(ShellKind shell, bool useOnCd)
    {
        var completion = shell switch
        {
            ShellKind.PowerShell => PowerShell,
            ShellKind.Bash => Bash,
            ShellKind.Zsh => Zsh,
            ShellKind.Fish => Fish,
            _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, "Supported shells: powershell, bash, zsh, fish.")
        };

        return useOnCd ? completion + OnCdHook(shell) : completion;
    }

    private static string OnCdHook(ShellKind shell) =>
        shell switch
        {
            ShellKind.PowerShell => PowerShellCdHook,
            ShellKind.Bash => BashCdHook,
            ShellKind.Zsh => ZshCdHook,
            ShellKind.Fish => FishCdHook,
            _ => string.Empty
        };

    private static string PowerShell => $$"""
        # dotver completion (PowerShell). Append this script to your profile:
        #   dotver completions powershell >> $PROFILE
        Register-ArgumentCompleter -CommandName dotver -Native -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            $elements = @($commandAst.CommandElements | ForEach-Object { $_.Extent.Text })
            $command = if ($elements.Count -gt 1) { $elements[1] } else { '' }
            $candidates = @()
            if ($elements.Count -le 2 -and $wordToComplete -notlike '-*') {
                $candidates = '{{Commands}}'.Split(' ')
            }
            elseif ($command -in 'use','default') {
                $candidates = @(dotver __complete tokens 2>$null)
            }
            elseif ($command -in 'local','pin','exec','each','which','install','shell','env','info') {
                $candidates = @(dotver __complete sdk-tokens 2>$null)
            }
            elseif ($command -in 'uninstall','upgrade') {
                $candidates = @(dotver __complete versions 2>$null)
            }
            elseif ($command -eq 'unalias') {
                $candidates = @(dotver __complete aliases 2>$null)
            }
            elseif ($command -eq 'completions') {
                $candidates = @('powershell','bash','zsh','fish')
            }
            $candidates |
                Where-Object { $_ -like "$wordToComplete*" } |
                ForEach-Object { [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_) }
        }

        """;

    private static string Bash => $$"""
        # dotver completion (bash). Add to ~/.bashrc:
        #   source <(dotver completions bash)
        # Dynamic candidates are read line-by-line and never re-expanded
        # (no compgen -W on command output, which would execute $() tokens).
        _dotver_from() {
            local kind="$1" line
            while IFS= read -r line; do
                [[ $line == "$cur"* ]] && COMPREPLY+=("$line")
            done < <(dotver __complete "$kind" 2>/dev/null)
        }
        _dotver() {
            local cur cmd
            COMPREPLY=()
            cur="${COMP_WORDS[COMP_CWORD]}"
            cmd="${COMP_WORDS[1]:-}"
            if [[ $COMP_CWORD -eq 1 ]]; then
                local word
                for word in {{Commands}}; do
                    [[ $word == "$cur"* ]] && COMPREPLY+=("$word")
                done
                return 0
            fi
            case "$cmd" in
                use|default) _dotver_from tokens ;;
                local|pin|exec|each|which|install|shell|env|info) _dotver_from sdk-tokens ;;
                uninstall|upgrade) _dotver_from versions ;;
                unalias) _dotver_from aliases ;;
                completions)
                    local shell
                    for shell in powershell bash zsh fish; do
                        [[ $shell == "$cur"* ]] && COMPREPLY+=("$shell")
                    done ;;
            esac
        }
        complete -F _dotver dotver

        """;

    private static string Zsh => $$"""
        #compdef dotver
        # dotver completion (zsh). Save as _dotver in a directory on your fpath, or:
        #   source <(dotver completions zsh)
        _dotver() {
            local -a candidates
            if (( CURRENT == 2 )); then
                candidates=({{Commands}})
            else
                case "${words[2]}" in
                    use|default)
                        candidates=(${(f)"$(dotver __complete tokens 2>/dev/null)"}) ;;
                    local|pin|exec|each|which|install|shell|env|info)
                        candidates=(${(f)"$(dotver __complete sdk-tokens 2>/dev/null)"}) ;;
                    uninstall|upgrade)
                        candidates=(${(f)"$(dotver __complete versions 2>/dev/null)"}) ;;
                    unalias)
                        candidates=(${(f)"$(dotver __complete aliases 2>/dev/null)"}) ;;
                    completions)
                        candidates=(powershell bash zsh fish) ;;
                esac
            fi
            compadd -- $candidates
        }
        compdef _dotver dotver

        """;

    private const string Fish = """
        # dotver completion (fish). Save to ~/.config/fish/completions/dotver.fish
        complete -c dotver -f
        complete -c dotver -n '__fish_use_subcommand' -a 'dashboard home list ls current explain use local pin default alias unalias ensure sync install scan audit outdated upgrade list-remote ls-remote uninstall doctor prune register-root exec each which shell env info tools workloads runtime config infer lock prompt init-ci mirror self-update self-uninstall completions deactivate'
        complete -c dotver -n '__fish_seen_subcommand_from use default' -a '(dotver __complete tokens 2>/dev/null)'
        complete -c dotver -n '__fish_seen_subcommand_from local pin exec each which install shell env info' -a '(dotver __complete sdk-tokens 2>/dev/null)'
        complete -c dotver -n '__fish_seen_subcommand_from uninstall upgrade' -a '(dotver __complete versions 2>/dev/null)'
        complete -c dotver -n '__fish_seen_subcommand_from unalias' -a '(dotver __complete aliases 2>/dev/null)'
        complete -c dotver -n '__fish_seen_subcommand_from completions' -a 'powershell bash zsh fish'

        """;

    private const string PowerShellCdHook = """
        # dotver auto-DOTNET_ROOT on directory change (direct environment assignment)
        function global:__dotver_sync_root {
            $root = dotver env --on-cd 2>$null
            if ($root) { $env:DOTNET_ROOT = $root.Trim() }
        }
        $global:__dotver_original_prompt = $function:prompt
        function global:prompt {
            if ($global:__dotver_last_pwd -ne $PWD.Path) {
                $global:__dotver_last_pwd = $PWD.Path
                __dotver_sync_root
            }
            if ($global:__dotver_original_prompt) { & $global:__dotver_original_prompt } else { "PS $($executionContext.SessionState.Path.CurrentLocation)> " }
        }

        """;

    private const string BashCdHook = """
        # dotver auto-DOTNET_ROOT on directory change
        __dotver_cd_hook() {
            if [[ "${__DOTVER_LAST_PWD:-}" != "$PWD" ]]; then
                __DOTVER_LAST_PWD="$PWD"
                local root
                root="$(dotver env --on-cd 2>/dev/null)"
                if [[ -n "$root" ]]; then
                    export DOTNET_ROOT="$root"
                fi
            fi
        }
        case ";${PROMPT_COMMAND:-};" in
            *";__dotver_cd_hook;"*) ;;
            *) PROMPT_COMMAND="__dotver_cd_hook${PROMPT_COMMAND:+;$PROMPT_COMMAND}" ;;
        esac

        """;

    private const string ZshCdHook = """
        # dotver auto-DOTNET_ROOT on directory change
        __dotver_chpwd() {
            local root
            root="$(dotver env --on-cd 2>/dev/null)"
            if [[ -n "$root" ]]; then
                export DOTNET_ROOT="$root"
            fi
        }
        autoload -Uz add-zsh-hook
        add-zsh-hook chpwd __dotver_chpwd

        """;

    private const string FishCdHook = """
        # dotver auto-DOTNET_ROOT on directory change
        function __dotver_on_pwd --on-variable PWD
            set -l root (dotver env --on-cd 2>/dev/null)
            if test -n "$root"
                set -gx DOTNET_ROOT "$root"
            end
        end

        """;
}




