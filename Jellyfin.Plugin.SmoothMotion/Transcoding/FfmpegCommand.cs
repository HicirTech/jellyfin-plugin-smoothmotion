using System;
using System.Collections.Generic;
using System.Text;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// An ffmpeg command line as the server builds it, split into arguments so that single options can be changed.
/// </summary>
/// <remarks>
/// Arguments keep their quotes. Splitting follows the rules the runtime uses to turn the line back into
/// arguments: whitespace separates, double quotes group, and a backslash before a quote escapes it.
/// </remarks>
internal sealed class FfmpegCommand
{
    private readonly List<string> _arguments;

    private FfmpegCommand(List<string> arguments)
    {
        _arguments = arguments;
    }

    /// <summary>
    /// Gets the number of arguments.
    /// </summary>
    public int Count => _arguments.Count;

    /// <summary>
    /// Splits a command line into arguments.
    /// </summary>
    /// <param name="commandLine">The command line, without the program.</param>
    /// <returns>The command.</returns>
    public static FfmpegCommand Parse(string commandLine)
    {
        var arguments = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
            {
                current.Append(c).Append('"');
                i++;
                continue;
            }

            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            arguments.Add(current.ToString());
        }

        return new FfmpegCommand(arguments);
    }

    /// <summary>
    /// Quotes a value so that it stays one argument.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The quoted value.</returns>
    public static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// Counts the arguments equal to a given one.
    /// </summary>
    /// <param name="argument">The argument.</param>
    /// <returns>How often it occurs.</returns>
    public int CountOf(string argument) => _arguments.FindAll(a => a == argument).Count;

    /// <summary>
    /// Gets a value indicating whether the command contains an argument.
    /// </summary>
    /// <param name="argument">The argument.</param>
    /// <returns><c>true</c> when it does.</returns>
    public bool Contains(string argument) => _arguments.Contains(argument);

    /// <summary>
    /// Gets a value indicating whether an option occurs with a given value.
    /// </summary>
    /// <param name="option">The option, such as <c>-map</c>.</param>
    /// <param name="value">The value, as written.</param>
    /// <returns><c>true</c> when the pair occurs.</returns>
    public bool Contains(string option, string value) => IndexOfPair(option, value) >= 0;

    /// <summary>
    /// Gets the value that follows the first occurrence of an option, without its quotes.
    /// </summary>
    /// <param name="option">The option, such as <c>-ss</c>.</param>
    /// <returns>The value, or <c>null</c> when the option is missing or has none.</returns>
    public string? ValueOf(string option)
    {
        var index = _arguments.IndexOf(option);
        return index >= 0 && index + 1 < _arguments.Count ? Unquote(_arguments[index + 1]) : null;
    }

    /// <summary>
    /// Replaces the value of an option that has a given value.
    /// </summary>
    /// <param name="option">The option, such as <c>-map</c>.</param>
    /// <param name="value">The value to look for.</param>
    /// <param name="replacement">The new value.</param>
    /// <returns><c>true</c> when the pair was found.</returns>
    public bool ReplacePair(string option, string value, string replacement)
    {
        var index = IndexOfPair(option, value);
        if (index < 0)
        {
            return false;
        }

        _arguments[index + 1] = replacement;
        return true;
    }

    /// <summary>
    /// Removes the first occurrence of an option and its value.
    /// </summary>
    /// <param name="option">The option.</param>
    /// <returns><c>true</c> when it was found.</returns>
    public bool RemoveWithValue(string option)
    {
        var index = _arguments.IndexOf(option);
        if (index < 0 || index + 1 >= _arguments.Count)
        {
            return false;
        }

        _arguments.RemoveRange(index, 2);
        return true;
    }

    /// <summary>
    /// Inserts arguments after the value of the first occurrence of an option.
    /// </summary>
    /// <param name="option">The option, such as <c>-i</c>.</param>
    /// <param name="arguments">The arguments, quoted where they need to be.</param>
    /// <returns><c>true</c> when the option was found.</returns>
    public bool InsertAfterValueOf(string option, params string[] arguments)
    {
        var index = _arguments.IndexOf(option);
        if (index < 0 || index + 1 >= _arguments.Count)
        {
            return false;
        }

        _arguments.InsertRange(index + 2, arguments);
        return true;
    }

    /// <summary>
    /// Puts arguments in front of all others, where options for the whole command go.
    /// </summary>
    /// <param name="arguments">The arguments, quoted where they need to be.</param>
    public void Prepend(params string[] arguments) => _arguments.InsertRange(0, arguments);

    /// <summary>
    /// Inserts arguments before the first occurrence of an argument.
    /// </summary>
    /// <param name="argument">The argument, such as <c>-i</c>.</param>
    /// <param name="arguments">The arguments, quoted where they need to be.</param>
    /// <returns><c>true</c> when the argument was found.</returns>
    public bool InsertBefore(string argument, params string[] arguments)
    {
        var index = _arguments.IndexOf(argument);
        if (index < 0)
        {
            return false;
        }

        _arguments.InsertRange(index, arguments);
        return true;
    }

    /// <summary>
    /// Changes the last argument, which names the output.
    /// </summary>
    /// <param name="edit">Turns the argument, without its quotes, into the new one.</param>
    public void EditLast(Func<string, string> edit) => _arguments[^1] = Quote(edit(Unquote(_arguments[^1])));

    /// <summary>
    /// Changes the value of the first occurrence of an option.
    /// </summary>
    /// <param name="option">The option, such as <c>-vf</c>.</param>
    /// <param name="edit">Turns the value, without its quotes, into the new one.</param>
    /// <returns><c>true</c> when the option was found.</returns>
    public bool EditValue(string option, Func<string, string> edit)
    {
        var index = _arguments.IndexOf(option);
        if (index < 0 || index + 1 >= _arguments.Count)
        {
            return false;
        }

        _arguments[index + 1] = Quote(edit(Unquote(_arguments[index + 1])));
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => string.Join(' ', _arguments);

    private static string Unquote(string argument)
        => argument.Replace("\\\"", "\u0000", StringComparison.Ordinal)
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("\u0000", "\"", StringComparison.Ordinal);

    private int IndexOfPair(string option, string value)
    {
        for (var i = 0; i + 1 < _arguments.Count; i++)
        {
            if (_arguments[i] == option && _arguments[i + 1] == value)
            {
                return i;
            }
        }

        return -1;
    }
}
