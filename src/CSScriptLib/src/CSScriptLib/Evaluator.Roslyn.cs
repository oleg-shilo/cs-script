#region License...

//-----------------------------------------------------------------------------
// Date:	20/12/15	Time: 9:00
// Module:	CSScriptLib.Eval.Roslyn.cs
//
// This module contains the definition of the Roslyn Evaluator class. Which wraps the common functionality
// of the Mono.CScript.Evaluator class (compiler as service)
//
// Written by Oleg Shilo (oshilo@gmail.com)
//----------------------------------------------
// The MIT License (MIT)
// Copyright (c) 2004-2026 Oleg Shilo
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software
// and associated documentation files (the "Software"), to deal in the Software without restriction,
// including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so,
// subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial
// portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT
// LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.
// IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
// WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE
// SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
//----------------------------------------------

#endregion License...

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

//using Microsoft.CodeAnalysis;
//using Microsoft.CodeAnalysis.CSharp.Scripting
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Text;
using csscript;
using CSScripting;
using CSScripting.CodeDom;
using static System.Environment;

// <summary>
//<package id="Microsoft.Net.Compilers" version="1.2.0-beta-20151211-01" targetFramework="net45" developmentDependency="true" />
// Roslyn limitations:
// Script cannot have namespaces
// File-less (in-memory assemblies) cannot be referenced
// The compiled assembly is a file-less assembly so it cannot be referenced in other scripts in a normal way but only via Roslyn
// All script types are nested classes !????
// Compiling time is heavily affected by number of ref assemblies (Mono is not affected)
// Everything (e.g. class code) is compiled as a nested class with the parent class name
// "Submission#N" and the number-sign makes it extremely difficult to reference from other scripts
// </summary>
namespace CSScriptLib
{
    /// <summary>
    /// </summary>
    /// <seealso cref="CSScriptLib.IEvaluator"/>
    public class RoslynEvaluator : EvaluatorBase<RoslynEvaluator>, IEvaluator
    {
        ScriptOptions compilerSettings = ScriptOptions.Default;

        /// <summary>
        /// Loads and returns set of referenced assemblies.
        /// <para>Note: the set of assemblies is cleared on Reset.</para>
        /// </summary>
        /// <returns>The method result.</returns>
        public override Assembly[] GetReferencedAssemblies()
        {
            // Note all ref assemblies are already loaded as the Evaluator interface is "align" to
            // behave as Mono evaluator, which only referenced already loaded assemblies but not
            // file locations
            var assemblies = CompilerSettings.MetadataReferences
                                             .OfType<PortableExecutableReference>()
                                             .Select(r => Assembly.LoadFile(r.FilePath))
                                             .Distinct()
                                             .ToArray();

            if (!assemblies.Any() && refAssemblies.Any())
                return refAssemblies.Distinct().ToArray();  // new referencing mechanism based on CSharpCompilation.Create(...
            else
                return assemblies;    // old referencing mechanism based on CSharpScript.Create(...
                                      // should be removed when Globals.DefaultRoslynCompilationToScript is permanently false
        }

        /// <summary>
        /// Gets or sets the compiler settings.
        /// </summary>
        /// <value>The compiler settings.</value>
        public ScriptOptions CompilerSettings
        {
            get => compilerSettings;
            set => compilerSettings = value;
        }

        /// <summary>
        /// Loads the assemblies implementing Roslyn compilers.
        /// <para>
        /// Roslyn compilers are extremely heavy and loading the compiler assemblies for with the
        /// first evaluation call can take a significant time to complete (in some cases up to 4
        /// seconds) while the consequent calls are very fast.
        /// </para>
        /// <para>
        /// You may want to call this method to pre-load the compiler assembly your script
        /// evaluation performance.
        /// </para>
        /// </summary>
        public static void LoadCompilers()
        {
            CSharpScript.EvaluateAsync("1 + 2"); //this will loaded all required assemblies
        }

        // NOTE: it's important to keep ToMetadataOnCore and ToMetadataOnFramework in separate methods to prevent
        // JIT from loading the code that is not compatible with the host app CLR version
        static AssemblyMetadata ToMetadata(Assembly asm) => Runtime.IsCore ? ToMetadataOnCore(asm) : ToMetadataOnFramework(asm);

        static AssemblyMetadata ToMetadataOnCore(Assembly asm)
        {
            // this way of loading metadata is faster than the one based on reading the assembly file
            // but TryGetRawMetadata is not available on .NET Framework
            unsafe
            {
                if (asm.TryGetRawMetadata(out var blob, out var length))
                    return AssemblyMetadata.Create(ModuleMetadata.CreateFromMetadata((IntPtr)blob, length));
                return null;
            }
        }

        static AssemblyMetadata ToMetadataOnFramework(Assembly asm)
        {
            // this way of loading metadata is slower than the one based on TryGetRawMetadata
            // but TryGetRawMetadata is not available on .NET Framework

            var asmPath = asm.Location();
            if (asmPath.HasText())
                try
                {
                    byte[] assemblyBytes = File.ReadAllBytes(asmPath);
                    var moduleMetadata = ModuleMetadata.CreateFromImage(assemblyBytes);
                    var assemblyMetadata = AssemblyMetadata.Create(moduleMetadata);
                    return assemblyMetadata;
                }
                catch { }
            return null;
        }

        /// <summary>
        /// Compiles the specified script text.
        /// </summary>
        /// <param name="scriptText">The script text.</param>
        /// <param name="scriptFile">The script file.</param>
        /// <param name="info">The information.</param>
        /// <returns>The method result.</returns>
        /// <exception cref="CSScriptLib.CompilerException"></exception>
        override protected (byte[] asm, byte[] pdb, Project project) Compile(string scriptText, string scriptFile, CompileInfo info)
        {
            // http://www.michalkomorowski.com/2016/10/roslyn-how-to-create-custom-debuggable_27.html

            string tempScriptFile = null;
            var compileSymbols = new List<string>();

            try
            {
                if (scriptText == null && scriptFile != null) // if scriptText is not empty then the directives are already there
                {
                    scriptText = File.ReadAllText(scriptFile);
                    if (this.Directives.Any() && scriptText.IsNotEmpty())
                    {
                        scriptText = this.Directives.JoinBy(NewLine) + NewLine + scriptText;
                    }
                }

                int scriptHash = base.GetHashFor(scriptText, scriptFile);

                if (IsCachingEnabled)
                {
                    if (scriptCache.ContainsKey(scriptHash))
                        return scriptCache[scriptHash];
                }

                ////////////////////////////////////////

                var mapping = new Dictionary<(int, int), (string, int)>();
                var lightParser = new CSharpParser(scriptText, false);
                List<string> extraRefs = [];

                if (scriptFile == null && (lightParser.Imports.Any() || lightParser.Precompilers.Any()))
                {
                    tempScriptFile = CSScript.GetScriptTempFile();
                    File.WriteAllText(tempScriptFile, scriptText);
                }

                if (lightParser.Precompilers.Any())
                {
                    var precompiliationResult = base.PrecompileScript(scriptFile ?? tempScriptFile, lightParser);

                    if (precompiliationResult != null)
                    {
                        tempScriptFile ??= CSScript.GetScriptTempFile();
                        File.WriteAllText(tempScriptFile, precompiliationResult.Content);
                        scriptText = precompiliationResult.Content;

                        if (precompiliationResult?.NewReferences?.Any() == true)
                        {
                            extraRefs.AddRange(precompiliationResult.NewReferences);
                        }

                        if (precompiliationResult?.NewCompilerOptions.HasText() ?? false)
                        {
                            info ??= new CompileInfo();
                            info.CompilerOptions += " " + precompiliationResult.NewCompilerOptions;
                        }
                    }

                    info?.CompilerOptions.GetCompilerOptionsSymbols().TunnelToEnvironmentVariables();
                }

                SourceCodeKind effectiveCodeKind =
                    info?.CodeKind ?? (Globals.DefaultRoslynCompilationToScript ? SourceCodeKind.Script : SourceCodeKind.Regular);

                bool mergeToSingleSource = Globals.DefaultRoslynCompilationToScript;

                if (!mergeToSingleSource && effectiveCodeKind == SourceCodeKind.Script)
                {
                    mergeToSingleSource = true; // SourceCodeKind.Script can only work with a single source file
                }

                ScriptParser primaryScriptParser = null;
                Dictionary<string, (int usingsCount, string[] code)> importedSources = null; // file, usings count, code lines

                if (scriptFile == null && tempScriptFile == null) // if a script contains imports or precompilers tempScriptFile will not be empty
                {
                    if (!DisableReferencingFromCode)
                    {
                        var localDir = this.GetType().Assembly.Location()?.GetDirName();
                        if (localDir.HasText())
                            ReferenceAssembliesFromCode(scriptText, localDir);
                    }

                    if (this.IsDebug)
                    {
                        tempScriptFile = CSScript.GetScriptTempFile();
                        File.WriteAllText(tempScriptFile, scriptText);
                    }

                    if (mergeToSingleSource)
                    {
                        scriptText = $"#line 1 \"{tempScriptFile ?? "script"}\"{Environment.NewLine}" + scriptText;
                    }
                }
                else
                {
                    importedSources = new();

                    var searchDirs = new[] { scriptFile?.GetDirName(), this.GetType().Assembly.Location()?.GetDirName() };
                    primaryScriptParser = new ScriptParser(scriptFile ?? tempScriptFile, searchDirs, false);

                    var combinedScript = new List<string>();

                    // only needed while we still do mergeToSingleSource, when this option is removed the mapping and the '#line' directives
                    // will be also removed as they are not needed for correct error reporting as each file will be compiled separately
                    void add_code_mapping(string file, string[] codeLines, int lineOffset)
                    {
                        int start = combinedScript.Count;
                        combinedScript.AddRange(codeLines);
                        int end = combinedScript.Count;
                        mapping[(start, end)] = (file, lineOffset);
                    }

                    var single_source = scriptFile.ChangeExtension(".g" + scriptFile.GetExtension());
                    foreach (string file in primaryScriptParser.FilesToCompile.Skip(1))
                    {
                        var rawCode = File.ReadAllText(file);

                        if (!file.EndsWith(Globals.InjectedAttributesPrefix) && lightParser.Precompilers.Any())
                        {
                            var precompResult = base.PrecompileImportedScript(rawCode, lightParser);

                            if (precompResult != null)
                                rawCode = precompResult.Content;
                        }

                        if (mergeToSingleSource)
                        {
                            var parts = rawCode.SeparateUsingsFromCode();
                            var usings = parts[0].GetLines();
                            var code = parts[1];

                            usings = parts[0].GetLines();
                            code = parts[1];

                            importedSources[file] = (usings.Count(), code.GetLines());
                            add_code_mapping(file, usings, 0);
                        }
                        else
                        {
                            importedSources[file] = (0, rawCode.GetLines());
                        }
                    }

                    if (mergeToSingleSource)
                    {
                        combinedScript.Add($"#line 1 \"{(scriptFile ?? tempScriptFile)}\"");
                        add_code_mapping(scriptFile, scriptText.GetLines(), 0);

                        foreach (string file in importedSources.Keys)
                        {
                            (var usings_count, var code) = importedSources[file];

                            combinedScript.Add($"#line {usings_count + 1} \"{file}\"");
                            add_code_mapping(file, code, usings_count);
                        }

                        scriptText = combinedScript.JoinBy(Environment.NewLine);
                    }

                    if (!DisableReferencingFromCode)
                        foreach (var asm in ProbeAssembliesOf(primaryScriptParser, searchDirs))
                            ReferenceAssembly(asm);
                }

                ////////////////////////////////////////

                // PrepareRefAssemblies just updates CompilerSettings.MetadataReferences
                // however SourceCodeKind.Script will require completely different referencing mechanism
                if (info?.CodeKind != SourceCodeKind.Script && Globals.DefaultRoslynCompilationToScript)
                    PrepareRefAssemblies();

                var scriptOptions = CompilerSettings;

                // Apply language version for non-script scenarios
                if (effectiveCodeKind != SourceCodeKind.Script && info?.LanguageVersion != null)
                {
                    scriptOptions = scriptOptions.WithLanguageVersion(info.LanguageVersion);
                }

                Compilation compilation;


                if (IsDebug)
                    compileSymbols.AddRange(["DEBUG", "TRACE"]);

                compileSymbols.AddRange(CSScript.EvaluatorConfig.CompilerOptions.GetCompilerOptionsSymbols()); // global compiler options
                compileSymbols.AddRange(info?.CompilerOptions.GetCompilerOptionsSymbols() ?? []);              // this execution specific compiler options

                var parserOptions = new CSharpParseOptions(
                        kind: effectiveCodeKind,
                            preprocessorSymbols: compileSymbols,
                            languageVersion: info?.LanguageVersion ?? LanguageVersion.Latest);

                SyntaxTree createTree(string code, string path) =>
                    SyntaxFactory.ParseSyntaxTree(code, parserOptions, path, encoding: Encoding.Default);

                var scriptSyntaxTrees = new List<SyntaxTree>();
                scriptSyntaxTrees.Add(createTree(scriptText, scriptFile));

                if (!mergeToSingleSource)
                {
                    if (primaryScriptParser != null)
                    {
                        foreach (string file in primaryScriptParser.FilesToCompile.Skip(1))
                        {
                            // the imported code may have been precompiled as part of the main script
                            // precompilation so try to get the precompiled code first before reading from file
                            var importedCode = importedSources?[file].code?.JoinBy(Environment.NewLine) ?? File.ReadAllText(file);
                            scriptSyntaxTrees.Add(createTree(importedCode, file));
                        }
                    }
                }
                var references = new List<MetadataReference>();

                var standardRefs = AppDomain.CurrentDomain
                                   .GetAssemblies()
                                   .Where(a => a.IsFrameworkAssembly()) // all SDK assemblies from appdomain
                                   .ToArray();

                var explicitRefs = this.refAssemblies.Except(standardRefs); // standardRefs from host code and script code

                var allRefs = standardRefs.Concat(explicitRefs).Concat(extraRefs.Select(x => Assembly.LoadFrom(x))).Distinct().ToList();

                allRefs = FilterAssemblies(allRefs).ToList();

                foreach (var asm in allRefs)
                {
                    AssemblyMetadata metadata = ToMetadata(asm);

                    if (metadata != null)
                    {
                        var mdRef = metadata.GetReference();

                        var aliases = AliasesOf(asm);

                        if (aliases.Any() && mdRef is PortableExecutableReference peRef)
                            mdRef = peRef.WithProperties(peRef.Properties.WithAliases(aliases));

                        references.Add(mdRef);
                    }
                }

                // switch (effectiveCodeKind)
                switch (info?.CodeKind)
                {
                    case SourceCodeKind.Script:
                        compilation = CSharpCompilation.CreateScriptCompilation(
                                          assemblyName: "Script" + Guid.NewGuid(),
                                              scriptSyntaxTrees.First(),
                                              references,
                                              returnType: typeof(object));
                        break;

                    case SourceCodeKind.Regular:
                        compilation = CSharpCompilation.Create(
                                          assemblyName: "Script" + Guid.NewGuid(),
                                              syntaxTrees: scriptSyntaxTrees,
                                              references: references,
                                              options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                        break;

                    default:
                        {
                            if (Globals.DefaultRoslynCompilationToScript)
                            {
                                // The old pre v4.14.0 behavior that for the all info?.CodeKind that is null or
                                // not SourceCodeKind.Script, the CSharpScript.Create was invoked, which is
                                // effectively a script compilation and not a regular compilation.
                                // This is preserved for backward compatibility but it is not the default behavior
                                // of the current codebase as it can be confusing and can cause issues with some scenarios
                                // like PublishSingleFile apps where script compilation is the only option.
                                //
                                // Note, since modern Roslyn API allows CSharpCompilation.CreateScriptCompilation,
                                // it is preferred to use it for SourceCodeKind.Script unless Globals.DefaultRoslynCompilationToScript
                                // dictates otherwise. One of the reasons is that old CSharpScript.Create does not support
                                // PreprocessorSymbols

                                compilation = CSharpScript.Create(scriptText, scriptOptions)
                                                          .GetCompilation();
                            }
                            else
                            {
                                compilation = CSharpCompilation.Create(
                                              assemblyName: "Script" + Guid.NewGuid(),
                                              syntaxTrees: scriptSyntaxTrees,
                                              references: references,
                                              options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                            }
                        }
                        break;
                }

                var entryPoint = compilation.GetEntryPoint(CancellationToken.None);
                if (info != null && entryPoint != null)
                {
                    info.ScriptEntryPoint = entryPoint.MetadataName;
                    info.ScriptEntryPointType = $"{entryPoint.ContainingNamespace.MetadataName}.{entryPoint?.ContainingType.MetadataName}";
                }

                if (info?.AssemblyName.HasText() == true)
                    compilation = compilation.WithAssemblyName(info.AssemblyName);

                if (this.IsDebug)
                    compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(OptimizationLevel.Debug));

                compilation = compilation.WithOptions(compilation.Options.WithScriptClassName(info?.RootClass ?? Globals.RootClassName)
                                                                         .WithOutputKind(OutputKind.DynamicallyLinkedLibrary));

                using (var pdb = new MemoryStream())
                using (var asm = new MemoryStream())
                {
                    var emitOptions = new EmitOptions(false, CSScript.EvaluatorConfig.PdbFormat);

                    EmitResult result;

                    if (IsDebug)
                    {
                        if (CSScript.EvaluatorConfig.PdbFormat == DebugInformationFormat.Embedded)
                            result = compilation.Emit(asm, options: emitOptions);
                        else
                            result = compilation.Emit(asm, pdb, options: emitOptions);
                    }
                    else
                        result = compilation.Emit(asm);

                    if (!result.Success)
                    {
                        IEnumerable<Diagnostic> failures = result.Diagnostics.Where(d => d.IsWarningAsError ||
                                                                                         d.Severity == DiagnosticSeverity.Error);
                        var message = new StringBuilder();
                        foreach (Diagnostic diagnostic in failures)
                        {
                            string error_location = "";
                            if (diagnostic.Location.IsInSource)
                            {
                                var error_pos = diagnostic.Location.GetLineSpan().StartLinePosition;

                                int error_line = error_pos.Line + 1;
                                int error_column = error_pos.Character + 1;
                                var source = diagnostic.Location.SourceTree.FilePath;

                                if (mergeToSingleSource)
                                {
                                    // the actual source contains an injected '#line' directive of
                                    // compiled with debug symbols so increment line after formatting
                                    if (mapping.Any())
                                        (source, error_line) = mapping.Translate(error_line);
                                    else
                                        error_line--; // no mapping as it was a single file so translation is minimal
                                }

                                error_location = $"{(source.HasText() ? source : "<script>")}({error_line},{error_column}): ";
                            }
                            message.AppendLine($"{error_location}error {diagnostic.Id}: {diagnostic.GetMessage()}");
                        }

                        bool cs0518_Object = failures.Any(x => x.Id == "CS0518" && x.GetMessage().Contains("'System.Object'"));
                        bool cs0518_Void = failures.Any(x => x.Id == "CS0518" && x.GetMessage().Contains("'System.Void'"));
                        bool cs0012_CoreLib = failures.Any(x => x.Id == "CS0012" && x.GetMessage().Contains("System.Private.CoreLib"));
                        bool cs0012_Object = failures.Any(x => x.Id == "CS0012" && x.GetMessage().Contains("System.Object"));

                        if (cs0518_Object && cs0518_Void && cs0012_CoreLib && effectiveCodeKind == SourceCodeKind.Regular)
                        {
                            message.AppendLine();
                            message.AppendLine("This error can be caused by Roslyn compilation using SourceCodeKind being set to Regular. " +
                                               "Try to specify SourceCodeKind.Script with the RoslynEvaluator.Compile(...) or set it " +
                                               "globally with `Globals.DefaultRoslynCompilationToScript = true`");
                        }
                        else if (cs0012_Object)
                        {
                            message.AppendLine();
                            message.AppendLine("This error can be caused by installing a new version of .NET with some old dependencies still not being updated." +
                                "If you installed new .NET version recently you may want to ensure CS-Script is configured to use it. Execute 'css -self-rt' to verify it.");
                        }

                        var errors = message.ToString();

                        throw new CompilerException(errors);
                    }
                    else
                    {
                        (byte[] asm, byte[] pdb) binaries;

                        asm.Seek(0, SeekOrigin.Begin);
                        byte[] buffer = asm.GetBuffer();

                        // if (info?.AssemblyFile != null && info?.CodeKind != SourceCodeKind.Script)
                        if (info?.AssemblyFile != null)
                            File.WriteAllBytes(info.AssemblyFile, buffer);

                        if (IsDebug && CSScript.EvaluatorConfig.PdbFormat != DebugInformationFormat.Embedded)
                        {
                            pdb.Seek(0, SeekOrigin.Begin);
                            byte[] pdbBuffer = pdb.GetBuffer();

                            if (info != null && info.PdbFile.IsEmpty() && info.AssemblyFile.IsNotEmpty())
                                info.PdbFile = Path.ChangeExtension(info.AssemblyFile, ".pdb");

                            if (info?.PdbFile != null)
                                File.WriteAllBytes(info.PdbFile, pdbBuffer);

                            binaries = (buffer, pdbBuffer);
                        }
                        else
                            binaries = (buffer, null);

                        if (IsCachingEnabled)
                            scriptCache[scriptHash] = (binaries.asm, binaries.pdb, null);

                        if (Globals.AlwaysEmitRoslynProject && scriptFile == null && tempScriptFile == null)
                        {
                            tempScriptFile = CSScript.GetScriptTempFile();
                            File.WriteAllText(tempScriptFile, scriptText);
                        }

                        var scriptSourceFile = tempScriptFile ?? scriptFile;

                        var project = (mergeToSingleSource || scriptSourceFile == null) ?
                            null :
                            ProjectBuilder.GenerateProjectFor(scriptSourceFile, false);

                        if (project != null)
                        {
                            var fileBasedAsms = allRefs
                                .Where(x => !x.IsDynamic && x.Location().HasText())
                                .Select(x => x.Location())
                                .Distinct()
                                .ToArray();

                            // for troubleshooting
                            // var newAsms = fileBasedAsms.Except(project.Refs).ToList(); // test host, xunit, VSIDE assemblies, etc.

                            // Update project references and imports to be the ones that have been used for compilation.
                            // Note: we exclude in-memory assemblies as Project can only hold asm paths.
                            // This is where Project.reft paradigm is incompatible with Roslyn.
                            // Not a big issue as Project is only used for script analysis and troubleshooting.
                            project.Refs = fileBasedAsms;
                            project.Script = scriptSourceFile;
                            project.Files = primaryScriptParser?.FilesToCompile ?? [scriptSourceFile];
                        }

                        return (binaries.asm, binaries.pdb, project);
                    }
                }
            }
            finally
            {
                if (this.IsDebug)
                    CSScript.NoteTempFile(tempScriptFile);
                else
                    tempScriptFile.FileDelete(false);
            }
        }

        /// <summary>
        /// References the given assembly.
        /// <para>
        /// It is safe to call this method multiple times for the same assembly. If the assembly
        /// already referenced it will not be referenced again.
        /// </para>
        /// </summary>
        /// <param name="assembly">The assembly instance.</param>
        /// <param name="aliases">The optional aliases for the assembly.</param>
        /// <returns>
        /// The instance of the <see cref="T:CSScriptLib.IEvaluator"/> to allow fluent interface.
        /// </returns>
        /// <exception cref="System.Exception">
        /// Current version of {EngineName} doesn't support referencing assemblies " + "which are
        /// not loaded from the file location.
        /// </exception>
        public override IEvaluator ReferenceAssembly(Assembly assembly, string[] aliases = null)
        {
            //Microsoft.Net.Compilers.1.2.0 - beta
            if (assembly.Location.IsEmpty() && !Runtime.IsSingleFileApplication)
                throw new Exception(
                    $"Current version of Roslyn-based evaluator does not support referencing assemblies " +
                     "which are not loaded from the file location.");

            if (!refAssemblies.Contains(assembly))
            {
                refAssemblies.Add(assembly);
                if (aliases != null)
                    refAssembliesAliases[assembly] = aliases;
            }
            return this;
        }

        /// <summary>
        /// Evaluates (executes) the specified script text, which is a top-level C# code.
        /// <para>It is the most direct equivalent of "eval" available in dynamic languages. This method is only
        /// available for Roslyn evaluator.</para>
        /// You can evaluate simple expressions:
        /// <code>
        /// var result = CSScript.Evaluator.Eval("1 + 2");
        /// </code>
        /// Or it can be a complex script, which defines its own types:
        /// <code>
        /// var calc = CSScript.Evaluator
        ///                    .Eval(@"using System;
        ///                            public class Script
        ///                            {
        ///                                public int Sum(int a, int b)
        ///                                {
        ///                                    return a+b;
        ///                                }
        ///                            }
        ///
        ///                            return new Script();");
        /// int sum = calc.Sum(1, 2);
        /// </code>
        /// <remarks>
        /// Note <see cref="IEvaluator.Eval"/> compiles and executes the script in the current AppDoman.
        /// All AppDomain loaded assemblies of the AppDomain being referenced from the script regardless of
        /// <see cref="CSScript.EvaluatorConfig"></see> setting.
        /// <para>During the script compilation, this method uses:
        /// <para>
        /// <c>CompileInfo.CodeKind=Microsoft.CodeAnalysis.SourceCodeKind.Script</c>.
        /// </para>
        /// This is the only option that supports script execution for applications published with
        /// PublishSingleFile option.</para>
        /// </remarks>
        /// <para>This method is the only option that supports script execution for applications published with
        /// PublishSingleFile option.</para>
        /// </summary>
        /// <param name="scriptText">The script text.</param>
        /// <returns>
        /// The object returned by the script.
        /// </returns>
        /// <exception cref="System.Exception">This method is only available for Roslyn evaluator.</exception>
        /// <exception cref="System.InvalidOperationException">Script entry point method could be found.</exception>
        public new dynamic Eval(string scriptText)
        {
            if (this.GetType() != typeof(RoslynEvaluator))
                throw new Exception("This method is only available for Roslyn evaluator.");

            var info = new CompileInfo { CodeKind = SourceCodeKind.Script };
            var asm = CompileCode(scriptText, info);

            var entryPointType = asm.GetType($".{info.RootClass}", true, false);
            var entryPointMethod = entryPointType?.GetTypeInfo().GetDeclaredMethod(info.ScriptEntryPoint) ?? throw new InvalidOperationException("Script entry point method could be found.");

            // var allTypes = asm.GetTypes(); // [1] is our method. Will be needed if SourceCodeKind.Script support is extended to "LoadCode" API

            var submissionFactory = (Func<object[], Task<object>>)entryPointMethod.CreateDelegate(typeof(Func<object[], Task<object>>));
            dynamic instance = submissionFactory.Invoke(new object[] { null, null }).Result;

            return instance;
        }

        /// <summary>
        /// Evals the specified script text.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="scriptText">The script text.</param>
        /// <param name="info">The information.</param>
        /// <returns></returns>
        /// <exception cref="System.Exception">
        /// This method is only available for Roslyn evaluator.
        /// or
        /// The parameter `{nameof(info)}.{nameof(info.CodeKind)}` must be set to `{nameof(SourceCodeKind.Script)}`.
        /// </exception>
        /// <exception cref="System.InvalidOperationException">Script entry point method could be found.</exception>
        public T Eval<T>(string scriptText, CompileInfo info)
        {
            // triggered by #355: Error in Eval using a referenced assembly with unloading enabled.

            if (this.GetType() != typeof(RoslynEvaluator))
                throw new Exception("This method is only available for Roslyn evaluator.");

            if (info.CodeKind != SourceCodeKind.Script)
                throw new Exception($"The parameter `{nameof(info)}.{nameof(info.CodeKind)}` must be set to `{nameof(SourceCodeKind.Script)}`.");

            var asm = CompileCode(scriptText, info);
            info.LoadedAssembly = asm;

            var entryPointType = asm.GetType($".{info.RootClass}", true, false);
            var entryPointMethod = entryPointType?.GetTypeInfo().GetDeclaredMethod(info.ScriptEntryPoint) ?? throw new InvalidOperationException("Script entry point method could be found.");

            // var allTypes = asm.GetTypes(); // [1] is our method. Will be needed if SourceCodeKind.Script support is extended to "LoadCode" API

            var submissionFactory = (Func<object[], Task<object>>)entryPointMethod.CreateDelegate(typeof(Func<object[], Task<object>>));
            dynamic instance = submissionFactory.Invoke(new object[] { null, null }).Result;

            return instance;
        }

        List<Assembly> refAssemblies = new List<Assembly>();
        Dictionary<Assembly, string[]> refAssembliesAliases = new Dictionary<Assembly, string[]>();

        string[] AliasesOf(Assembly assembly) => refAssembliesAliases.TryGetValue(assembly, out var aliases) ? aliases : [];

        IEvaluator PrepareRefAssemblies()
        {
            var refAsms = FilterAssemblies(refAssemblies);

            foreach (var assembly in refAsms)
            {
                if (assembly != null)//this check is needed when trying to load partial name assemblies that result in null
                {
                    if (assembly.Location() == null)
                    {
                        CompilerSettings = CompilerSettings.AddReferences(assembly);
                    }
                    else
                    {
                        bool isUserAllowedAssembly = FilterAssembliesLocations(new[] { assembly.Location() }).Any();
                        if (isUserAllowedAssembly)
                        {
                            if (!CompilerSettings.MetadataReferences.OfType<PortableExecutableReference>().Any(r => r.FilePath.SamePathAs(assembly.Location)))
                            {
                                var aliases = AliasesOf(assembly);

                                if (aliases.Any())
                                {
                                    var mdRef = MetadataReference.CreateFromFile(
                                        assembly.Location(),
                                        new MetadataReferenceProperties().WithAliases(aliases));

                                    CompilerSettings = CompilerSettings.AddReferences(mdRef);
                                }
                                else
                                    CompilerSettings = CompilerSettings.AddReferences(assembly);
                            }
                        }
                    }
                }
            }

            // var standardRefs = CompilerSettings.MetadataReferences.OfType<PortableExecutableReference>()
            //                            .Select(r => r.FilePath.GetFileName())
            //                            .OrderBy(x => x)
            //                            .ToArray();
            return this;
        }

        /// <summary>
        /// Resets Evaluator.
        /// <para>
        /// Resetting means clearing all referenced assemblies, recreating evaluation infrastructure
        /// (e.g. compiler setting) and reconnection to or recreation of the underlying compiling services.
        /// </para>
        /// <para>
        /// Optionally the default current AppDomain assemblies can be referenced automatically with
        /// <paramref name="referenceDomainAssemblies"/>.
        /// </para>
        /// </summary>
        /// <param name="referenceDomainAssemblies">
        /// if set to <c>true</c> the default assemblies of the current AppDomain will be referenced
        /// (see <see
        /// cref="M:CSScriptLib.EvaluatorBase`1.ReferenceDomainAssemblies(CSScriptLib.DomainAssemblies)"/> method).
        /// </param>
        /// <returns>The freshly initialized instance of the <see cref="T:CSScriptLib.IEvaluator"/>.</returns>
        public override IEvaluator Reset(bool referenceDomainAssemblies = true)
        {
            refAssemblies.Clear();
            refAssembliesAliases.Clear();
            CompilerSettings = ScriptOptions.Default;

            if (referenceDomainAssemblies)
                ReferenceDomainAssemblies();

            return this;
        }

        /// <summary>
        /// Clones itself as <see cref="CSScriptLib.IEvaluator"/>.
        /// <para>
        /// This method returns a freshly initialized copy of the
        /// <see cref="CSScriptLib.IEvaluator"/>. The cloning 'depth' can be
        /// controlled by the <paramref name="copyRefAssemblies"/>.
        /// </para>
        /// <para>
        /// This method is a convenient technique when multiple
        /// <see cref="CSScriptLib.IEvaluator"/> instances are required (e.g.
        /// for concurrent script evaluation).
        /// </para>
        /// </summary>
        /// <param name="copyRefAssemblies">if set to <c>true</c> all referenced
        ///     assemblies from the parent <see cref="CSScriptLib.IEvaluator"/>
        ///     will be referenced in the cloned copy.</param>
        /// <returns>The freshly initialized instance of the
        ///     <see cref="CSScriptLib.IEvaluator"/>.</returns>
        public override IEvaluator Clone(bool copyRefAssemblies = true)
        {
            var clone = new RoslynEvaluator();
            if (copyRefAssemblies)
            {
                clone.Reset(false);
                foreach (var a in this.GetReferencedAssemblies())
                    clone.ReferenceAssembly(a);

                clone.refAssembliesAliases.AddItems(this.refAssembliesAliases);
            }
            return clone;
        }
    }

    static class localExtensions
    {
        public static (string file, int line) Translate(this Dictionary<(int, int), (string, int)> mapping, int line)
        {
            foreach ((int start, int end) range in mapping.Keys)
                if (range.start <= line && line <= range.end)
                {
                    (string file, int lineOffset) = mapping[range];
                    return (file, line - range.start + lineOffset);
                }

            return ("", 0);
        }

        static public string[] SeparateUsingsFromCode(this string code)
        {
            SyntaxTree tree = CSharpSyntaxTree.ParseText(code);
            CompilationUnitSyntax root = tree.GetCompilationUnitRoot();
            int pos = root.Usings.FullSpan.End;

            return new[] { code.Substring(0, pos).TrimEnd(), code.Substring(pos) };
        }
    }
}