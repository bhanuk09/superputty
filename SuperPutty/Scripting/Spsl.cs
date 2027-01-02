/*
 * https://github.com/jimradford/superputty/blob/master/License.txt
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using log4net;
using SuperPutty;
using SuperPutty.Data;
using SuperPutty.Utils;

namespace SuperPuTTY.Scripting
{
    /// <summary>SuperPuTTY Scripting Language</summary>
    public class SPSL
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(SPSL));

        /// <summary>Holds the Key and associate Key entry</summary>
        private class SPSLFunction
        {
            internal string command;
            internal Func<string, CommandData> function;

            public SPSLFunction(string cmd, Func<string, CommandData> func)
            {
                command = cmd;
                function = func;
            }
        }

        /// <summary>Available SPSL Functions and their associated handlers</summary>
        private static SPSLFunction[] keywords = new SPSLFunction[]
        {
            new SPSLFunction("SENDKEY", Commands.SendKeyHandler),
            new SPSLFunction("OPENSESSION", Commands.OpenSessionHandler),
            new SPSLFunction("CLOSESESSION", Commands.CloseSessionHandler),
            new SPSLFunction("SENDCHAR", Commands.SendCharHandler),
            new SPSLFunction("SENDLINE", Commands.SendLineHandler),
            new SPSLFunction("SLEEP", Commands.SleepHandler),
            new SPSLFunction("PROMPT", Commands.PromptHandler),
            new SPSLFunction("PWDPROMPT", Commands.PrivatePromptHandler)
        };

        /// <summary>Try to parse a script line into commands and arguments</summary>
        /// <param name="line">The line to parse</param>
        /// <param name="commandData">A <seealso cref="CommandData"/> object with commands and keystrokes</param>
        /// <returns>true on success, false on failure, CommandData will be null for commands not requiring data to be sent</returns>        
        public static bool TryParseScriptLine(String line, out CommandData commandData)
        {
            commandData = null;
            if (string.IsNullOrEmpty(line)
                || line.StartsWith("#")) // a comment line, ignore
            {
                return false;
            }


            string command = string.Empty;
            string args = string.Empty;

            int index = line.IndexOf(' ');
            if (index > 0)
            {
                command = line.Substring(0, index);
                args = line.Substring(index + 1).TrimEnd();
            }
            else
            {
                command = line.ToUpperInvariant().TrimEnd();
            }

            // lookup command and execute action associated with it.                
            Func<String, CommandData> spslCommand = MatchCommand(command);
            if (spslCommand != null)
            {
                commandData = spslCommand(args);
                return true;
            }
            else
            {
                Log.WarnFormat("Command {0} Not Supported", command);
                return false;
            }
        }

        private static readonly Regex VarPattern = new Regex(@"<%=?\s*Var\((.+?)\)\s*%>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SplitSuffixPattern = new Regex(@"^(?<key>.+?)\.Split\((?<delim>[^)]+)\)\[(?<index>\d+)\]$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string GetSessionProperty(SessionData session, string key)
        {
            switch (key.Trim().ToLowerInvariant())
            {
                case "session.name":
                    return session.SessionName ?? string.Empty;
                case "session.id":
                    return session.SessionId ?? string.Empty;
                case "session.hostname":
                case "session.host":
                    return session.Host ?? string.Empty;
                case "session.port":
                    return session.Port.ToString();
                case "session.proto":
                case "session.protocol":
                    return session.Proto.ToString();
                case "session.username":
                    return session.Username ?? string.Empty;
                case "session.puttysession":
                    return session.PuttySession ?? string.Empty;
                default:
                    return null;
            }
        }

        /// <summary>Resolve SPSL placeholders such as &lt;%Var(Session.Name)%&gt; or &lt;%Var(Session.Name.Split(--)[1])%&gt; against a session.</summary>
        public static string ResolveVariables(string text, SessionData session)
        {
            if (string.IsNullOrEmpty(text) || session == null)
            {
                return text;
            }

            return VarPattern.Replace(text, match =>
            {
                string expr = match.Groups[1].Value.Trim();
                Match splitMatch = SplitSuffixPattern.Match(expr);
                if (splitMatch.Success)
                {
                    string baseValue = GetSessionProperty(session, splitMatch.Groups["key"].Value);
                    if (baseValue == null)
                    {
                        return match.Value;
                    }

                    string delim = splitMatch.Groups["delim"].Value;
                    int index;
                    if (!int.TryParse(splitMatch.Groups["index"].Value, out index))
                    {
                        return match.Value;
                    }

                    string[] parts = baseValue.Split(new[] { delim }, StringSplitOptions.None);
                    return (index >= 0 && index < parts.Length) ? parts[index] : string.Empty;
                }

                string value = GetSessionProperty(session, expr);
                return value ?? match.Value;
            });
        }

        private sealed class IfFrame
        {
            public bool ParentActive;
            public bool BranchMatched;
            public bool CurrentActive;
        }

        private static string StripQuotes(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 && ((s[0] == '"' && s[s.Length - 1] == '"') || (s[0] == '\'' && s[s.Length - 1] == '\'')))
            {
                return s.Substring(1, s.Length - 2);
            }
            return s;
        }

        private static readonly Regex IfDirectivePattern = new Regex(@"^IF(?:\s+(?<cond>.+)|(?<cond>\(.+))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ElifDirectivePattern = new Regex(@"^ELIF(?:\s+(?<cond>.+)|(?<cond>\(.+))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static bool TryExtractDirectiveCondition(Regex pattern, string line, out string condition)
        {
            Match m = pattern.Match(line);
            if (m.Success)
            {
                condition = m.Groups["cond"].Value.Trim();
                return true;
            }
            condition = null;
            return false;
        }

        private static List<string> SplitKeywordOutsideQuotes(string input, string keyword)
        {
            List<string> parts = new List<string>();
            if (string.IsNullOrEmpty(input))
            {
                return parts;
            }

            char quote = '\0';
            int start = 0;
            int i = 0;
            while (i < input.Length)
            {
                char c = input[i];
                if (quote != '\0')
                {
                    if (c == quote)
                    {
                        quote = '\0';
                    }
                    i++;
                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quote = c;
                    i++;
                    continue;
                }

                if (i + keyword.Length <= input.Length
                    && string.Compare(input, i, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    bool leftBoundary = i > 0 && char.IsWhiteSpace(input[i - 1]);
                    bool rightBoundary = (i + keyword.Length < input.Length) && char.IsWhiteSpace(input[i + keyword.Length]);
                    if (leftBoundary && rightBoundary)
                    {
                        parts.Add(input.Substring(start, i - start).Trim());
                        i += keyword.Length;
                        start = i;
                        continue;
                    }
                }

                i++;
            }

            parts.Add(input.Substring(start).Trim());
            return parts;
        }

        private static List<string> SplitCsvRespectingQuotes(string list)
        {
            List<string> items = new List<string>();
            if (string.IsNullOrEmpty(list))
            {
                return items;
            }

            char quote = '\0';
            int start = 0;
            for (int i = 0; i < list.Length; i++)
            {
                char c = list[i];
                if (quote != '\0')
                {
                    if (c == quote)
                    {
                        quote = '\0';
                    }
                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quote = c;
                }
                else if (c == ',')
                {
                    items.Add(list.Substring(start, i - start));
                    start = i + 1;
                }
            }

            items.Add(list.Substring(start));
            return items;
        }

        private static string StripOuterParens(string s)
        {
            s = s.Trim();
            while (s.Length >= 2 && s[0] == '(' && s[s.Length - 1] == ')')
            {
                int depth = 0;
                char quote = '\0';
                bool wrapsWhole = true;
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (quote != '\0')
                    {
                        if (c == quote) quote = '\0';
                        continue;
                    }
                    if (c == '"' || c == '\'') { quote = c; continue; }
                    if (c == '(') depth++;
                    else if (c == ')')
                    {
                        depth--;
                        if (depth == 0 && i < s.Length - 1)
                        {
                            wrapsWhole = false;
                            break;
                        }
                    }
                }
                if (!wrapsWhole || depth != 0) break;
                s = s.Substring(1, s.Length - 2).Trim();
            }
            return s;
        }

        private static bool EvaluateAtom(string atom, SessionData session)
        {
            atom = StripOuterParens(atom);
            Match m;

            m = Regex.Match(atom, @"^(?<left>.+?)\s+NOT\s+CONTAINS\s+(?<right>.+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string left = StripQuotes(ResolveVariables(m.Groups["left"].Value, session));
                string right = StripQuotes(ResolveVariables(m.Groups["right"].Value, session));
                return left.IndexOf(right, StringComparison.OrdinalIgnoreCase) < 0;
            }

            m = Regex.Match(atom, @"^(?<left>.+?)\s+CONTAINS\s+(?<right>.+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string left = StripQuotes(ResolveVariables(m.Groups["left"].Value, session));
                string right = StripQuotes(ResolveVariables(m.Groups["right"].Value, session));
                return left.IndexOf(right, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            m = Regex.Match(atom, @"^(?<left>.+?)\s+NOT\s+IN\s*\((?<list>[^)]*)\)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string left = StripQuotes(ResolveVariables(m.Groups["left"].Value, session));
                List<string> items = SplitCsvRespectingQuotes(m.Groups["list"].Value);
                return !items.Any(item => string.Equals(left, StripQuotes(ResolveVariables(item, session)), StringComparison.OrdinalIgnoreCase));
            }

            m = Regex.Match(atom, @"^(?<left>.+?)\s+IN\s*\((?<list>[^)]*)\)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string left = StripQuotes(ResolveVariables(m.Groups["left"].Value, session));
                List<string> items = SplitCsvRespectingQuotes(m.Groups["list"].Value);
                return items.Any(item => string.Equals(left, StripQuotes(ResolveVariables(item, session)), StringComparison.OrdinalIgnoreCase));
            }

            m = Regex.Match(atom, @"^(?<left>.+?)\s*!=\s*(?<right>.+)$");
            if (m.Success)
            {
                string left = StripQuotes(ResolveVariables(m.Groups["left"].Value, session));
                string right = StripQuotes(ResolveVariables(m.Groups["right"].Value, session));
                return !string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }

            m = Regex.Match(atom, @"^(?<left>.+?)\s*==\s*(?<right>.+)$");
            if (m.Success)
            {
                string left = StripQuotes(ResolveVariables(m.Groups["left"].Value, session));
                string right = StripQuotes(ResolveVariables(m.Groups["right"].Value, session));
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        /// <summary>Evaluate an IF/ELIF condition expression against a session.</summary>
        public static bool EvaluateCondition(string condition, SessionData session)
        {
            if (string.IsNullOrWhiteSpace(condition))
            {
                return false;
            }

            // Split raw condition before resolving variables so session values containing AND/OR cannot alter parsing.
            List<string> orParts = SplitKeywordOutsideQuotes(StripOuterParens(condition), "OR");
            foreach (string orPart in orParts)
            {
                List<string> andParts = SplitKeywordOutsideQuotes(orPart, "AND");
                if (andParts.Count > 0 && andParts.All(atom => EvaluateAtom(atom, session)))
                {
                    return true;
                }
            }
            return false;
        }

        private static void ApplyIfDirective(Stack<IfFrame> stack, string condition, SessionData session)
        {
            bool parentActive = stack.Count == 0 || stack.Peek().CurrentActive;
            bool cond = parentActive && EvaluateCondition(condition, session);
            stack.Push(new IfFrame { ParentActive = parentActive, BranchMatched = cond, CurrentActive = cond });
        }

        private static bool ApplyElifDirective(Stack<IfFrame> stack, string condition, SessionData session)
        {
            if (stack.Count == 0)
            {
                return false;
            }

            IfFrame top = stack.Peek();
            if (!top.ParentActive || top.BranchMatched)
            {
                top.CurrentActive = false;
            }
            else
            {
                bool cond = EvaluateCondition(condition, session);
                top.BranchMatched = cond;
                top.CurrentActive = cond;
            }
            return true;
        }

        private static bool ApplyElseDirective(Stack<IfFrame> stack)
        {
            if (stack.Count == 0)
            {
                return false;
            }

            IfFrame top = stack.Peek();
            top.CurrentActive = top.ParentActive && !top.BranchMatched;
            top.BranchMatched = true;
            return true;
        }

        /// <summary>Execute parsed SPSL lines for a single session with IF/ELIF/ELSE/ENDIF and variable substitution.</summary>
        public static void ExecuteLines(string[] scriptlines, SessionData session, Action<CommandData> dispatch)
        {
            ExecuteLines(scriptlines, new[] { session }, (index, command) => dispatch(command));
        }

        /// <summary>Execute parsed SPSL lines line-by-line across multiple target sessions.</summary>
        public static void ExecuteLines(string[] scriptlines, IList<SessionData> sessions, Action<int, CommandData> dispatch)
        {
            if (scriptlines == null || scriptlines.Length == 0)
            {
                return;
            }

            int targetCount = sessions != null ? sessions.Count : 0;
            Stack<IfFrame>[] stacks = new Stack<IfFrame>[targetCount];
            for (int i = 0; i < targetCount; i++)
            {
                stacks[i] = new Stack<IfFrame>();
            }
            Stack<IfFrame> fallbackStack = targetCount == 0 ? new Stack<IfFrame>() : null;

            foreach (string rawLine in scriptlines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#"))
                {
                    continue;
                }

                string condExpr;
                if (TryExtractDirectiveCondition(IfDirectivePattern, line, out condExpr))
                {
                    if (targetCount == 0)
                    {
                        ApplyIfDirective(fallbackStack, condExpr, null);
                    }
                    else
                    {
                        for (int i = 0; i < targetCount; i++)
                        {
                            ApplyIfDirective(stacks[i], condExpr, sessions[i]);
                        }
                    }
                    continue;
                }

                if (TryExtractDirectiveCondition(ElifDirectivePattern, line, out condExpr))
                {
                    if (targetCount == 0)
                    {
                        if (!ApplyElifDirective(fallbackStack, condExpr, null))
                        {
                            Log.WarnFormat("Unmatched ELIF in SPSL script: {0}", line);
                        }
                    }
                    else
                    {
                        bool anyMatched = true;
                        for (int i = 0; i < targetCount; i++)
                        {
                            anyMatched &= ApplyElifDirective(stacks[i], condExpr, sessions[i]);
                        }
                        if (!anyMatched)
                        {
                            Log.WarnFormat("Unmatched ELIF in SPSL script: {0}", line);
                        }
                    }
                    continue;
                }

                if (string.Equals(line, "ELSE", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCount == 0)
                    {
                        if (!ApplyElseDirective(fallbackStack))
                        {
                            Log.Warn("Unmatched ELSE in SPSL script.");
                        }
                    }
                    else
                    {
                        bool anyMatched = true;
                        for (int i = 0; i < targetCount; i++)
                        {
                            anyMatched &= ApplyElseDirective(stacks[i]);
                        }
                        if (!anyMatched)
                        {
                            Log.Warn("Unmatched ELSE in SPSL script.");
                        }
                    }
                    continue;
                }

                if (string.Equals(line, "ENDIF", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCount == 0)
                    {
                        if (fallbackStack.Count > 0) fallbackStack.Pop();
                        else Log.Warn("Unmatched ENDIF in SPSL script.");
                    }
                    else
                    {
                        bool anyPopped = true;
                        for (int i = 0; i < targetCount; i++)
                        {
                            if (stacks[i].Count > 0) stacks[i].Pop();
                            else anyPopped = false;
                        }
                        if (!anyPopped)
                        {
                            Log.Warn("Unmatched ENDIF in SPSL script.");
                        }
                    }
                    continue;
                }

                if (targetCount == 0)
                {
                    if (fallbackStack.Count == 0 || fallbackStack.Peek().CurrentActive)
                    {
                        CommandData command;
                        TryParseScriptLine(line, out command);
                        if (command != null)
                        {
                            dispatch(0, command);
                        }
                    }
                    continue;
                }

                List<int> activeTargets = new List<int>();
                for (int i = 0; i < targetCount; i++)
                {
                    if (stacks[i].Count == 0 || stacks[i].Peek().CurrentActive)
                    {
                        activeTargets.Add(i);
                    }
                }

                if (activeTargets.Count > 0)
                {
                    CommandData command;
                    TryParseScriptLine(line, out command);
                    if (command != null)
                    {
                        foreach (int idx in activeTargets)
                        {
                            dispatch(idx, command.WithResolvedVariables(sessions[idx]));
                        }
                    }
                }
            }

            if (targetCount == 0)
            {
                if (fallbackStack.Count > 0)
                {
                    Log.WarnFormat("Unclosed IF block in SPSL script ({0} unclosed).", fallbackStack.Count);
                }
            }
            else if (stacks[0].Count > 0)
            {
                Log.WarnFormat("Unclosed IF block in SPSL script ({0} unclosed).", stacks[0].Count);
            }
        }

        /// <summary>Execute a SPSL script Async</summary>
        /// <param name="scriptArgs">A <seealso cref="ExecuteScriptEventArgs"/> object containing the script to execute and parameters</param>
        public static void BeginExecuteScript(ExecuteScriptEventArgs scriptArgs)
        {
            string[] scriptlines = scriptArgs.Script.Split('\n');
            if (scriptlines.Length > 0
                && scriptArgs.IsSPSL)
            {
                new System.Threading.Thread(delegate ()
                {
                    int handle = scriptArgs.Handle.ToInt32();
                    ExecuteLines(scriptlines, scriptArgs.Session, command => command.SendToTerminal(handle));
                }).Start();
            }
        }

        /// <summary>Find Valid spsl script commands from lookup table and retrieve the Function to execute</summary>
        /// <param name="command">the SPSL command to lookup</param>
        /// <returns>The Function associated with the command or null of the command is invalid</returns>
        private static Func<string, CommandData> MatchCommand(string command)
        {
            return (from t 
                    in keywords
                    where String.Equals(t.command, command, StringComparison.OrdinalIgnoreCase)
                    select t.function).FirstOrDefault();
        }
    }
}
