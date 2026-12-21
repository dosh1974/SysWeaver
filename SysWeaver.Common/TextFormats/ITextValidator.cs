using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// How serious a <see cref="ValidationProblem"/> is
    /// </summary>
    public enum ValidationSeverity
    {
        /// <summary>
        /// The text is broken (ex: not well formed): an edit that causes it is refused
        /// </summary>
        Error,
        /// <summary>
        /// The text works but something is likely wrong or unsafe (reported, never refused)
        /// </summary>
        Warning,
    }

    /// <summary>
    /// A problem that a <see cref="IValidator"/> found in a text
    /// </summary>
    public sealed class ValidationProblem
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Severity.ToString(), Line > 0 ? String.Concat(" at line ", Line.ToString(), Column > 0 ? ", column " + Column : "") : "", ": ", Message);

        /// <summary>
        /// How serious it is
        /// </summary>
        public ValidationSeverity Severity;

        /// <summary>
        /// The line (1 is the first line), 0 if unknown
        /// </summary>
        public int Line;

        /// <summary>
        /// The column (1 is the first char of the line), 0 if unknown
        /// </summary>
        public int Column;

        /// <summary>
        /// What is wrong
        /// </summary>
        public String Message;

        /// <summary>
        /// The validator that found it (ex: "Json", "Svg")
        /// </summary>
        public String Source;

        /// <summary>
        /// Create an error
        /// </summary>
        /// <param name="source">The validator</param>
        /// <param name="message">What is wrong</param>
        /// <param name="line">The line (1 is the first line), 0 if unknown</param>
        /// <param name="column">The column (1 is the first char of the line), 0 if unknown</param>
        /// <returns>The problem</returns>
        public static ValidationProblem Error(String source, String message, int line = 0, int column = 0)
            => new ValidationProblem { Severity = ValidationSeverity.Error, Source = source, Message = message, Line = line, Column = column };

        /// <summary>
        /// Create a warning
        /// </summary>
        /// <param name="source">The validator</param>
        /// <param name="message">What is likely wrong</param>
        /// <param name="line">The line (1 is the first line), 0 if unknown</param>
        /// <param name="column">The column (1 is the first char of the line), 0 if unknown</param>
        /// <returns>The problem</returns>
        public static ValidationProblem Warning(String source, String message, int line = 0, int column = 0)
            => new ValidationProblem { Severity = ValidationSeverity.Warning, Source = source, Message = message, Line = line, Column = column };
    }

    /// <summary>
    /// Checks texts of some file types (ex: json, xml, svg).
    /// Register validators with the service manager, by registering a service that implements <see cref="IHaveValidators"/>: all validators of a file
    /// extension are run and their problems merged, so a validator only checks what is special to its format (ex: the svg validator expects the xml
    /// validator to report xml that isn't well formed).
    /// </summary>
    /// <remarks>Implementations are called concurrently and must be thread safe.</remarks>
    public interface IValidator
    {
        /// <summary>
        /// The name of the validator, used as <see cref="ValidationProblem.Source"/> (ex: "Json")
        /// </summary>
        String Name { get; }

        /// <summary>
        /// The file extensions that this validator checks: lower case, without the dot (ex: "json")
        /// </summary>
        IReadOnlyList<String> Extensions { get; }

        /// <summary>
        /// Check a text
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="extension">The file extension of the text (lower case, without the dot), one of <see cref="Extensions"/></param>
        /// <param name="cancel">Stop when cancelled (the time limit of the caller)</param>
        /// <returns>The problems found, empty or null if none</returns>
        ValueTask<IReadOnlyList<ValidationProblem>> Validate(String text, String extension, CancellationToken cancel);
    }

    /// <summary>
    /// Formats texts of some file types for people to read (ex: indents json and xml).
    /// Register beautifiers with the service manager, by registering a service that implements <see cref="IHaveBeautifiers"/>, the first one
    /// registered for an extension is used.
    /// </summary>
    /// <remarks>Implementations are called concurrently and must be thread safe.</remarks>
    public interface IBeautifier
    {
        /// <summary>
        /// The name of the beautifier (ex: "Json")
        /// </summary>
        String Name { get; }

        /// <summary>
        /// The file extensions that this beautifier formats: lower case, without the dot (ex: "json")
        /// </summary>
        IReadOnlyList<String> Extensions { get; }

        /// <summary>
        /// Format a text
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="extension">The file extension of the text (lower case, without the dot), one of <see cref="Extensions"/></param>
        /// <param name="cancel">Stop when cancelled (the time limit of the caller)</param>
        /// <returns>The formatted text (the same content)</returns>
        /// <exception cref="Exception">The text can't be formatted (ex: it isn't valid)</exception>
        ValueTask<String> Beautify(String text, String extension, CancellationToken cancel);
    }

    /// <summary>
    /// A service with validators: the service manager adds them when the service is registered and removes them when it's unregistered
    /// </summary>
    public interface IHaveValidators
    {
        /// <summary>
        /// The validators (read once, when the service is registered)
        /// </summary>
        IEnumerable<IValidator> Validators { get; }
    }

    /// <summary>
    /// A service with beautifiers: the service manager adds them when the service is registered and removes them when it's unregistered
    /// </summary>
    public interface IHaveBeautifiers
    {
        /// <summary>
        /// The beautifiers (read once, when the service is registered)
        /// </summary>
        IEnumerable<IBeautifier> Beautifiers { get; }
    }
}
