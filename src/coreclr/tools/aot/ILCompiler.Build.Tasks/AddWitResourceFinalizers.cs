// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Build.Tasks
{
    /// <summary>
    /// Gives the classes that "wit-bindgen" generates for imported resources a finalizer, so that the handle of an object
    /// that is not disposed is dropped once the object is collected. The generated classes drop it in Dispose only.
    /// A borrowed handle is not affected: the generated code disposes its object at the end of the call.
    /// </summary>
    public class AddWitResourceFinalizers : Task
    {
        private static readonly Regex s_resourceClass = new Regex(@"^\s*(?:internal|public) class (\w+)\s*: global::System\.IDisposable\b");

        [Required]
        public ITaskItem[] Files { get; set; }

        public override bool Execute()
        {
            foreach (ITaskItem file in Files)
            {
                string source = File.ReadAllText(file.ItemSpec);
                string result = AddFinalizers(source, out int resources, out int finalizers);
                if (resources != finalizers)
                {
                    Log.LogError($"'{file.ItemSpec}' does not have the code that wit-bindgen is expected to generate for resources: {finalizers} of {resources} classes got a finalizer. Set WasmWitFinalizeResources to false to use the bindings of this version of wit-bindgen as they are.");
                }
                else if (resources != 0)
                {
                    File.WriteAllText(file.ItemSpec, result);
                }
            }
            return !Log.HasLoggedErrors;
        }

        internal static string AddFinalizers(string source, out int resources, out int finalizers)
        {
            const string DisposeCall = "Dispose(true);";
            const string DropCondition = "if (disposing && Handle != 0) {";

            resources = 0;
            finalizers = 0;
            string name = null;
            bool hasFinalizer = false;
            bool inDispose = false;
            StringBuilder result = new StringBuilder(source.Length + 256);
            foreach (string line in source.Replace("\r\n", "\n").Split('\n'))
            {
                string text = line.Trim();
                string indent = line.Substring(0, line.Length - line.TrimStart().Length);
                Match match = s_resourceClass.Match(line);
                if (match.Success)
                {
                    name = match.Groups[1].Value;
                    hasFinalizer = false;
                    resources++;
                }

                if (name != null && text == DropCondition && hasFinalizer)
                {
                    result.Append(indent).Append("if (Handle != 0) {\n");
                    finalizers++;
                    name = null;
                    continue;
                }

                result.Append(line).Append('\n');
                if (name != null && text == DisposeCall)
                {
                    result.Append(indent).Append("global::System.GC.SuppressFinalize(this);\n");
                    inDispose = true;
                }
                else if (inDispose && text == "}")
                {
                    result.Append('\n').Append(indent).Append('~').Append(name).Append("() {\n");
                    result.Append(indent).Append("    Dispose(false);\n");
                    result.Append(indent).Append("}\n");
                    inDispose = false;
                    hasFinalizer = true;
                }
            }
            result.Length--; // The split adds one line end.
            return result.ToString();
        }
    }
}
