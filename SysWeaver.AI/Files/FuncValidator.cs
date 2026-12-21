using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// A validator made from a function, ex: the check of an application's document type (<see cref="AiDocumentType.Validator"/>)
    /// </summary>
    public sealed class FuncValidator : IValidator
    {
        /// <summary>
        /// Create a validator from a function
        /// </summary>
        /// <param name="name">The name of the validator</param>
        /// <param name="check">Checks a text and returns its problems (null or empty when it's valid). An exception is reported as an error.</param>
        /// <param name="extensions">The file extensions it checks (without the dot), none if it's only used where it's added by name</param>
        public FuncValidator(String name, Func<String, IEnumerable<ValidationProblem>> check, params String[] extensions)
        {
            ArgumentNullException.ThrowIfNull(check);
            Name = String.IsNullOrWhiteSpace(name) ? "Check" : name;
            Check = check;
            Extensions = extensions ?? [];
        }

        readonly Func<String, IEnumerable<ValidationProblem>> Check;

        /// <inheritdoc />
        public String Name { get; }

        /// <inheritdoc />
        public IReadOnlyList<String> Extensions { get; }

        /// <inheritdoc />
        public ValueTask<IReadOnlyList<ValidationProblem>> Validate(String text, String extension, CancellationToken cancel)
        {
            IReadOnlyList<ValidationProblem> res;
            try
            {
                res = Check(text ?? "")?.Where(x => x != null).ToArray() ?? [];
            }
            catch (Exception ex)
            {
                res = [Error(ex.Message)];
            }
            return ValueTask.FromResult(res);
        }

        /// <summary>
        /// An error (a change with it is refused when it's validated)
        /// </summary>
        /// <param name="message">What is wrong</param>
        /// <param name="line">The line (1 is the first), 0 if not known</param>
        /// <param name="column">The column (1 is the first), 0 if not known</param>
        /// <returns>The problem</returns>
        public static ValidationProblem Error(String message, int line = 0, int column = 0)
            => new ValidationProblem { Severity = ValidationSeverity.Error, Message = message, Line = line, Column = column };

        /// <summary>
        /// A warning (reported, a change with it is made)
        /// </summary>
        /// <param name="message">What may be wrong</param>
        /// <param name="line">The line (1 is the first), 0 if not known</param>
        /// <param name="column">The column (1 is the first), 0 if not known</param>
        /// <returns>The problem</returns>
        public static ValidationProblem Warning(String message, int line = 0, int column = 0)
            => new ValidationProblem { Severity = ValidationSeverity.Warning, Message = message, Line = line, Column = column };
    }
}
