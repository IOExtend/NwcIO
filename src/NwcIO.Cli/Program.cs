using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using NwcIO;
using NwcIO.Cli.Internal;
using NwcIO.Model;
using NwcIO.Model.Spatial;

namespace NwcIO.Cli;

internal static class Program
{
    private const string UsageText = """
        Usage: nwcio <input.nwc|input.nwd|input.nwf|input.nwl|input.nwf.xml|input_dir> [output.json|output.obj|output.glb|output.ifc|output.bcfzip|output.html|output.nwc] [options]
               nwcio --help | --version

        Reads Autodesk Navisworks files (.nwc, .nwd, .nwf) or assemblies of models
        and exports scene trees, properties, 3D transforms, materials, and 3D polygon meshes
        (IFC/GLB/OBJ/JSON/BCF/HTML/NWC) with BVH spatial acceleration, without requiring Navisworks.

        Arguments:
          <input>            Path to .nwc, .nwd, .nwf file, .nwl list, .nwf.xml manifest or a folder of .nwc models.
          [output]           Destination path for exported file (.json, .obj, .glb, .ifc, .bcfzip, .html, or .nwc).
                             Default for file: <input-without-ext>.json (or standard output if '-').
                             Default for folder: <dir>/<dirname>_assembly.glb (or standard output if '-').
                             Default for .nwf, .nwl and .nwf.xml: <input-without-ext>.glb (or standard output if '-').
                             Assembly --scene without [output] writes no default GLB.
                             Assembly --scene and [output] must use different paths.

        Options:
          --nwc <file.nwc>   Save or convert to a .nwc file (NwcIO layout)
          --scene <file.json> Export an IOScene scene document (.json)
          --scene-length-unit <unit> Override source length unit: ft, m, cm or mm (each component of an assembly)
          -i, --input <path> Add an input model; repeat to build a federation
          -o, --output <path> Explicit primary output path (required with multiple -i inputs unless --scene or --html-viewer is supplied)
          --recursive        Search subfolders for folder input
          --pattern <globs>  Semicolon-separated folder patterns (default: *.nwc)
          --sets-xml <file.xml> Export selection sets and search sets to Navisworks XML format (.xml)
          --timeliner-csv <file.csv> Export 4D TimeLiner schedule to CSV format (.csv)
          --timeliner-xml <file.xml> Export or import 4D TimeLiner schedule exchange XML (.xml)
          --timeliner-msproject <file.xml> Export or import 4D TimeLiner schedule in Microsoft Project XML (.xml)
          --timeliner-primavera <file.xer> Export or import 4D TimeLiner schedule in Primavera P6 XER (.xer)
          --link-timeliner   Auto-link schedule tasks to Selection Sets, Search Sets, or element names
          --timeliner-simulate <date> Run 4D simulation at specified date (e.g. 2026-06-15)
          --profiler <file.xml> Apply Navisworks Appearance Profiler color/transparency rules (.xml)
          --export-profiler <file.xml> Export Appearance Profiler rules to Navisworks XML format (.xml)
          --clash-xml <file.xml> Run clash detection and export Navisworks Clash Report XML (.xml)
          --clash-bcf <file.bcfzip> Run clash detection and export buildingSMART BCF 2.1 archive (.bcfzip)
          --clash-matrix <file.json> Execute multi-discipline coordination matrix and export JSON report
                                      Matrix tolerances are in document units
          --clash-matrix-md <file.md> Export clash matrix coordination report as Markdown table
          --clash-matrix-bcf <file.bcfzip> Export clash matrix conflicts to buildingSMART BCF 2.1 zip
          --clash-group <mode> Group clashes: proximity, element, grid, layer
          --clash-radius <units> Cluster radius in document units for proximity grouping (default: 1.0)
          --clash-tolerance <units> Clash detection tolerance in document units (default: 0.001)
          --diff <baseline.nwc> Compare model against baseline revision
          --diff-json <file.json> Export revision comparison report to JSON
          --diff-bcf <file.bcfzip> Export revision comparison to buildingSMART BCF 2.1 zip
          --diff-tolerance <units> Geometric displacement tolerance for diff in document units (default: 0.005)
          --grids <file.xml>   Load spatial grid system from XML (.xml)
          --export-grids <file.xml> Export extracted or loaded grid system to XML (.xml)
          --nwf-xml <file.xml> Export Navisworks federated coordination manifest (.nwf.xml)
          --ifc <file.ifc>   Export 3D geometry, materials, and properties to IFC (IFC2x3 / IFC4)
          --ifc-schema <schema> Target IFC schema: IFC2X3 (default) or IFC4 (Tessellation)
          --no-types         Exclude IFC type product definitions (IfcTypeProduct)
          --glb <file.glb>   Export 3D geometry and materials to glTF 2.0 Binary format (GLB)
          --obj <file.obj>   Export 3D geometry to Wavefront OBJ format
          --bcf <file.bcfzip> Export cross-model clashes to buildingSMART BCF 2.1 zip archive
          --viewpoints-bcf <file.bcfzip> Export saved viewpoints to buildingSMART BCF 2.1 zip archive
          --viewpoints-xml <file.xml>    Export saved viewpoints and redlines to Navisworks XML format
          --viewpoints       List saved viewpoints and cameras to standard output
          --html-viewer <file.html> Export one compressed, offline 3D WebGL HTML with all drawable geometry.
                                    With no primary output path, write only this HTML.
          --clash-html <file.html> Export interactive HTML clash detection report with matrix
          --local-coords     Export geometry in local coordinate space (default: world coordinates)
          --no-meshes        Disable 3D mesh geometry extraction
          --no-materials     Disable material and surface color extraction
          --catalog          Include raw container stream catalog (offsets, sizes, kinds)
          --no-transforms    Exclude 3D transform matrices from JSON export
          --no-tree          Skip reading the scene tree and exclude it from JSON export
          --max-property-refs <count> Cap expanded scene tree property and tab references (default: 134217728)
          --max-decompressed-stream-bytes <bytes> Cap one decompressed stream (default: 512 MiB)
          --max-total-decompressed-bytes <bytes> Cap all decompressed streams per file (default: 2 GiB)
          --no-indent        Write compact JSON instead of pretty-printed indented JSON
          --bvh-stats        Include Bounding Volume Hierarchy (BVH) spatial index statistics
          --raycast <coords> Perform 3D raycast test: "originX,originY,originZ,dirX,dirY,dirZ"
          --clashes          Run cross-model clash detection for multi-model assemblies
          --report           Print summary report to standard error
          -h, --help         Show this help message and exit
          -v, --version      Show version information and exit

        Input-type scope:
          --nwf-xml and --clashes require an assembly input: folder, .nwf, .nwl, .nwf.xml or
          several -i inputs.
          --sets-xml, --timeliner-csv, --grids and --export-grids require a
          single .nwc/.nwd input.
          --recursive and --pattern require folder input.

        Exit codes:
          0  Success
          1  Usage error (missing or invalid arguments)
          2  File or folder not found
          3  Data format error or parsing failure
        """;

    public static int Main(string[] args) => Run(args, null, null, null);

    internal static int Run(
        string[] args,
        Stream? stdoutStream = null,
        TextWriter? outWriter = null,
        TextWriter? errorWriter = null)
    {
        var @out = outWriter ?? Console.Out;
        var @err = errorWriter ?? Console.Error;

        if (args.Length == 0)
        {
            @out.WriteLine(UsageText);
            return 1;
        }

        string? inputPath = null;
        string? outputPath = null;
        var explicitInputPaths = new List<string>();
        string? explicitOutputPath = null;
        bool recursiveFolders = false;
        string? folderPattern = null;
        string? explicitObjPath = null;
        string? explicitGlbPath = null;
        string? explicitIfcPath = null;
        string? explicitNwcPath = null;
        string? explicitSetsXmlPath = null;
        string? explicitTimeLinerCsvPath = null;
        string? explicitTimeLinerXmlPath = null;
        string? explicitTimeLinerMsProjectPath = null;
        string? explicitTimeLinerPrimaveraPath = null;
        bool linkTimeLiner = false;
        string? explicitClashMatrixJsonPath = null;
        string? explicitClashMatrixMdPath = null;
        string? explicitClashMatrixBcfPath = null;
        string? simulateDateStr = null;
        string? explicitProfilerPath = null;
        string? explicitExportProfilerPath = null;
        string? explicitClashXmlPath = null;
        string? explicitClashBcfPath = null;
        string? explicitNwfXmlPath = null;
        string? explicitScenePath = null;
        NwcLengthUnit? sceneLengthUnit = null;
        double clashTolerance = 0.001;
        string? explicitBcfPath = null;
        string? explicitViewpointsBcfPath = null;
        string? explicitViewpointsXmlPath = null;
        string? explicitClashHtmlPath = null;
        string? explicitHtmlViewerPath = null;
        string? explicitDiffBaseline = null;
        string? explicitDiffJsonPath = null;
        string? explicitDiffBcfPath = null;
        string? explicitGridsPath = null;
        string? explicitExportGridsPath = null;
        double diffTolerance = 0.005;
        bool diffToleranceSpecified = false;
        string? clashGroupMode = null;
        double clashRadius = 1.0;
        string? raycastArg = null;
        NwcIfcSchemaVersion ifcSchema = NwcIfcSchemaVersion.Ifc2x3;
        bool exportIfcTypes = true;
        bool checkClashes = false;
        bool listViewpoints = false;
        bool bvhStats = false;
        bool worldCoords = true;
        bool readMeshes = true;
        bool readMaterials = true;
        bool includeCatalog = false;
        bool includeTransforms = true;
        bool includeTree = true;
        int? maxExpandedPropertyReferences = null;
        long? maxDecompressedStreamBytes = null;
        long? maxTotalDecompressedBytes = null;
        bool indent = true;
        bool printReport = false;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--help":
                case "-h":
                    @out.WriteLine(UsageText);
                    return 0;
                case "--version":
                case "-v":
                    var version = typeof(Program).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                        ?? typeof(Program).Assembly.GetName().Version?.ToString()
                        ?? "0.1.0";
                    @out.WriteLine($"nwcio {version}");
                    return 0;
                case "--catalog":
                    includeCatalog = true;
                    break;
                case "-i":
                case "--input":
                    if (!TryConsumeValue(args, ref i, arg, out string inputValue, @err)) return 1;
                    explicitInputPaths.Add(inputValue);
                    break;
                case "-o":
                case "--output":
                    if (!TryConsumeValue(args, ref i, arg, out explicitOutputPath, @err)) return 1;
                    break;
                case "--recursive":
                    recursiveFolders = true;
                    break;
                case "--pattern":
                    if (!TryConsumeValue(args, ref i, "--pattern", out folderPattern, @err)) return 1;
                    break;
                case "--no-transforms":
                    includeTransforms = false;
                    break;
                case "--no-tree":
                    includeTree = false;
                    break;
                case "--max-property-refs":
                    if (!TryConsumeValue(args, ref i, arg, out string maxRefsValue, @err)) return 1;
                    if (!int.TryParse(maxRefsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxRefs) || maxRefs <= 0)
                    {
                        @err.WriteLine($"Error: Invalid value '{maxRefsValue}' for {arg}. Expected an integer from 1 to 2147483647.");
                        return 1;
                    }
                    maxExpandedPropertyReferences = maxRefs;
                    break;
                case "--max-decompressed-stream-bytes":
                case "--max-total-decompressed-bytes":
                    if (!TryConsumeValue(args, ref i, arg, out string maxBytesValue, @err)) return 1;
                    if (!long.TryParse(maxBytesValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long maxBytes) || maxBytes <= 0)
                    {
                        @err.WriteLine($"Error: Invalid value '{maxBytesValue}' for {arg}. Expected a positive 64-bit integer in bytes.");
                        return 1;
                    }
                    if (arg == "--max-decompressed-stream-bytes")
                    {
                        maxDecompressedStreamBytes = maxBytes;
                    }
                    else
                    {
                        maxTotalDecompressedBytes = maxBytes;
                    }
                    break;
                case "--no-meshes":
                    readMeshes = false;
                    break;
                case "--no-materials":
                    readMaterials = false;
                    break;
                case "--local-coords":
                    worldCoords = false;
                    break;
                case "--bvh-stats":
                    bvhStats = true;
                    break;
                case "--clashes":
                    checkClashes = true;
                    break;
                case "--raycast":
                    if (!TryConsumeValue(args, ref i, "--raycast", out raycastArg, @err)) return 1;
                    var rayParts = raycastArg.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (rayParts.Length != 6 ||
                        !double.TryParse(rayParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                        !double.TryParse(rayParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                        !double.TryParse(rayParts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                        !double.TryParse(rayParts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                        !double.TryParse(rayParts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                        !double.TryParse(rayParts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    {
                        @err.WriteLine($"Error: Invalid raycast format '{raycastArg}'. Expected: ox,oy,oz,dx,dy,dz");
                        return 1;
                    }
                    break;
                case "--nwc":
                    if (!TryConsumeValue(args, ref i, "--nwc", out explicitNwcPath, @err)) return 1;
                    break;
                case "--scene":
                    if (!TryConsumeValue(args, ref i, "--scene", out explicitScenePath, @err)) return 1;
                    break;
                case "--scene-length-unit":
                    if (!TryConsumeValue(args, ref i, "--scene-length-unit", out string sceneUnitStr, @err)) return 1;
                    if (!TryParseSceneLengthUnit(sceneUnitStr, out var parsedSceneUnit))
                    {
                        @err.WriteLine($"Error: Invalid scene length unit '{sceneUnitStr}'. Use ft, m, cm or mm.");
                        return 1;
                    }
                    sceneLengthUnit = parsedSceneUnit;
                    break;
                case "--sets-xml":
                    if (!TryConsumeValue(args, ref i, "--sets-xml", out explicitSetsXmlPath, @err)) return 1;
                    break;
                case "--timeliner-csv":
                    if (!TryConsumeValue(args, ref i, "--timeliner-csv", out explicitTimeLinerCsvPath, @err)) return 1;
                    break;
                case "--timeliner-xml":
                    if (!TryConsumeValue(args, ref i, "--timeliner-xml", out explicitTimeLinerXmlPath, @err)) return 1;
                    break;
                case "--timeliner-msproject":
                case "--timeliner-msp":
                case "--export-msproject":
                    if (!TryConsumeValue(args, ref i, arg, out explicitTimeLinerMsProjectPath, @err)) return 1;
                    break;
                case "--timeliner-primavera":
                case "--timeliner-p6":
                case "--export-primavera":
                    if (!TryConsumeValue(args, ref i, arg, out explicitTimeLinerPrimaveraPath, @err)) return 1;
                    break;
                case "--link-timeliner":
                    linkTimeLiner = true;
                    break;
                case "--clash-matrix":
                    if (!TryConsumeValue(args, ref i, "--clash-matrix", out explicitClashMatrixJsonPath, @err)) return 1;
                    break;
                case "--clash-matrix-md":
                    if (!TryConsumeValue(args, ref i, "--clash-matrix-md", out explicitClashMatrixMdPath, @err)) return 1;
                    break;
                case "--clash-matrix-bcf":
                    if (!TryConsumeValue(args, ref i, "--clash-matrix-bcf", out explicitClashMatrixBcfPath, @err)) return 1;
                    break;
                case "--timeliner-simulate":
                    if (!TryConsumeValue(args, ref i, "--timeliner-simulate", out simulateDateStr, @err)) return 1;
                    if (!DateTimeOffset.TryParse(simulateDateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
                    {
                        @err.WriteLine($"Error: Unable to parse simulation date '{simulateDateStr}'. Expected format 'yyyy-MM-dd'.");
                        return 1;
                    }
                    break;
                case "--profiler":
                    if (!TryConsumeValue(args, ref i, "--profiler", out explicitProfilerPath, @err)) return 1;
                    break;
                case "--export-profiler":
                    if (!TryConsumeValue(args, ref i, "--export-profiler", out explicitExportProfilerPath, @err)) return 1;
                    break;
                case "--clash-xml":
                    if (!TryConsumeValue(args, ref i, "--clash-xml", out explicitClashXmlPath, @err)) return 1;
                    break;
                case "--clash-bcf":
                    if (!TryConsumeValue(args, ref i, "--clash-bcf", out explicitClashBcfPath, @err)) return 1;
                    break;
                case "--clash-group":
                    if (!TryConsumeValue(args, ref i, "--clash-group", out clashGroupMode, @err)) return 1;
                    if (clashGroupMode != "proximity" && clashGroupMode != "element" && clashGroupMode != "grid" && clashGroupMode != "layer")
                    {
                        @err.WriteLine($"Error: Invalid clash group mode '{clashGroupMode}'. Supported modes: proximity, element, grid, layer.");
                        return 1;
                    }
                    break;
                case "--clash-radius":
                    if (!TryConsumeValue(args, ref i, "--clash-radius", out string clashRadiusStr, @err) ||
                        !double.TryParse(clashRadiusStr, NumberStyles.Float, CultureInfo.InvariantCulture, out clashRadius) ||
                        double.IsNaN(clashRadius) || double.IsInfinity(clashRadius) || clashRadius <= 0)
                    {
                        @err.WriteLine($"Error: Invalid value for --clash-radius: '{clashRadiusStr}'. Expected positive number.");
                        return 1;
                    }
                    break;
                case "--html-viewer":
                case "--viewer":
                    if (!TryConsumeValue(args, ref i, arg, out explicitHtmlViewerPath, @err)) return 1;
                    break;
                case "--clash-tolerance":
                    if (!TryConsumeValue(args, ref i, "--clash-tolerance", out string clashTolStr, @err) ||
                        !double.TryParse(clashTolStr, NumberStyles.Float, CultureInfo.InvariantCulture, out clashTolerance) ||
                        double.IsNaN(clashTolerance) || double.IsInfinity(clashTolerance) || clashTolerance < 0)
                    {
                        @err.WriteLine($"Error: Invalid value for --clash-tolerance: '{clashTolStr}'. Expected non-negative number.");
                        return 1;
                    }
                    break;
                case "--diff":
                    if (!TryConsumeValue(args, ref i, "--diff", out explicitDiffBaseline, @err)) return 1;
                    break;
                case "--diff-json":
                    if (!TryConsumeValue(args, ref i, "--diff-json", out explicitDiffJsonPath, @err)) return 1;
                    break;
                case "--diff-bcf":
                    if (!TryConsumeValue(args, ref i, "--diff-bcf", out explicitDiffBcfPath, @err)) return 1;
                    break;
                case "--diff-tolerance":
                    diffToleranceSpecified = true;
                    if (!TryConsumeValue(args, ref i, "--diff-tolerance", out string diffTolStr, @err) ||
                        !double.TryParse(diffTolStr, NumberStyles.Float, CultureInfo.InvariantCulture, out diffTolerance) ||
                        double.IsNaN(diffTolerance) || double.IsInfinity(diffTolerance) || diffTolerance < 0)
                    {
                        @err.WriteLine($"Error: Invalid value for --diff-tolerance: '{diffTolStr}'. Expected non-negative number.");
                        return 1;
                    }
                    break;
                case "--grids":
                    if (!TryConsumeValue(args, ref i, "--grids", out explicitGridsPath, @err)) return 1;
                    break;
                case "--export-grids":
                    if (!TryConsumeValue(args, ref i, "--export-grids", out explicitExportGridsPath, @err)) return 1;
                    break;
                case "--nwf-xml":
                    if (!TryConsumeValue(args, ref i, "--nwf-xml", out explicitNwfXmlPath, @err)) return 1;
                    break;
                case "--ifc":
                    if (!TryConsumeValue(args, ref i, "--ifc", out explicitIfcPath, @err)) return 1;
                    break;
                case "--ifc-schema":
                    if (!TryConsumeValue(args, ref i, "--ifc-schema", out string schemaStr, @err)) return 1;
                    if (schemaStr.Equals("IFC4", StringComparison.OrdinalIgnoreCase))
                    {
                        ifcSchema = NwcIfcSchemaVersion.Ifc4;
                    }
                    else if (schemaStr.Equals("IFC2X3", StringComparison.OrdinalIgnoreCase))
                    {
                        ifcSchema = NwcIfcSchemaVersion.Ifc2x3;
                    }
                    else
                    {
                        @err.WriteLine($"Error: Invalid IFC schema '{schemaStr}'. Expected 'IFC2X3' or 'IFC4'.");
                        return 1;
                    }
                    break;
                case "--no-types":
                    exportIfcTypes = false;
                    break;
                case "--obj":
                    if (!TryConsumeValue(args, ref i, "--obj", out explicitObjPath, @err)) return 1;
                    break;
                case "--glb":
                    if (!TryConsumeValue(args, ref i, "--glb", out explicitGlbPath, @err)) return 1;
                    break;
                case "--bcf":
                    if (!TryConsumeValue(args, ref i, "--bcf", out explicitBcfPath, @err)) return 1;
                    break;
                case "--viewpoints-bcf":
                    if (!TryConsumeValue(args, ref i, "--viewpoints-bcf", out explicitViewpointsBcfPath, @err)) return 1;
                    break;
                case "--viewpoints-xml":
                    if (!TryConsumeValue(args, ref i, "--viewpoints-xml", out explicitViewpointsXmlPath, @err)) return 1;
                    break;
                case "--viewpoints":
                    listViewpoints = true;
                    break;
                case "--clash-html":
                    if (!TryConsumeValue(args, ref i, "--clash-html", out explicitClashHtmlPath, @err)) return 1;
                    break;
                case "--no-indent":
                    indent = false;
                    break;
                case "--report":
                    printReport = true;
                    break;
                default:
                    if (arg != "-" && arg.StartsWith('-'))
                    {
                        @err.WriteLine($"Error: Unrecognized option '{arg}'.");
                        @err.WriteLine(UsageText);
                        return 1;
                    }

                    if (inputPath is null)
                    {
                        inputPath = arg;
                    }
                    else if (outputPath is null)
                    {
                        outputPath = arg;
                    }
                    else
                    {
                        @err.WriteLine($"Error: Unexpected extra argument '{arg}'.");
                        return 1;
                    }

                    break;
            }
        }

        bool multipleInputs = explicitInputPaths.Count > 1;
        if (explicitInputPaths.Count > 0)
        {
            if (inputPath is not null || outputPath is not null)
            {
                @err.WriteLine("Error: -i/--input and -o/--output cannot be combined with positional input or output paths.");
                return 1;
            }
            if (multipleInputs && string.IsNullOrEmpty(explicitOutputPath) && string.IsNullOrEmpty(explicitScenePath) && explicitHtmlViewerPath is null)
            {
                @err.WriteLine("Error: -o/--output is required when using multiple -i/--input paths without --scene or --html-viewer.");
                return 1;
            }
            inputPath = explicitInputPaths[0];
            outputPath = explicitOutputPath;
        }
        else if (explicitOutputPath is not null)
        {
            if (outputPath is not null)
            {
                @err.WriteLine("Error: -o/--output cannot be combined with a positional output path.");
                return 1;
            }
            outputPath = explicitOutputPath;
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            @err.WriteLine("Error: Missing input file path.");
            @err.WriteLine(UsageText);
            return 1;
        }

        if (explicitDiffBaseline is null && (explicitDiffJsonPath != null || explicitDiffBcfPath != null || diffToleranceSpecified))
        {
            @err.WriteLine("Error: --diff-json, --diff-bcf, and --diff-tolerance require --diff <baseline>.");
            return 1;
        }

        bool isDirectory = Directory.Exists(inputPath);
        bool isFile = File.Exists(inputPath);
        bool isNwf = inputPath.EndsWith(".nwf", StringComparison.OrdinalIgnoreCase);
        bool isManifest = inputPath.EndsWith(".nwf.xml", StringComparison.OrdinalIgnoreCase) ||
            inputPath.EndsWith(".nwl", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(explicitScenePath))
        {
            if (!readMeshes || !readMaterials || !includeTransforms || !includeTree)
            {
                @err.WriteLine("Error: --scene cannot be combined with --no-meshes, --no-materials, --no-transforms or --no-tree.");
                return 1;
            }
        }

        if ((recursiveFolders || folderPattern is not null) && !isDirectory)
        {
            @err.WriteLine("Error: --recursive and --pattern are only supported for folder input.");
            return 1;
        }
        if (folderPattern is not null && SplitPatterns(folderPattern).Length == 0)
        {
            @err.WriteLine("Error: --pattern needs at least one non-empty pattern.");
            return 1;
        }

        if (isDirectory || isNwf || isManifest || multipleInputs)
        {
            if (explicitDiffBaseline != null || explicitDiffJsonPath != null || explicitDiffBcfPath != null || diffToleranceSpecified)
            {
                @err.WriteLine("Error: --diff, --diff-json, --diff-bcf, and --diff-tolerance are not supported for folder or .nwf assembly inputs.");
                return 1;
            }
            if (!string.IsNullOrEmpty(simulateDateStr))
            {
                @err.WriteLine("Error: --timeliner-simulate is not supported for folder or .nwf assembly inputs.");
                return 1;
            }
        }

        if (!isDirectory && !isFile)
        {
            @err.WriteLine($"Error: Input '{inputPath}' does not exist as file or directory.");
            return 2;
        }

        var readerOptions = new NwcReaderOptions
        {
            ReadMeshes = readMeshes,
            ReadMaterials = readMaterials,
            ReadPropertyRecords = true,
            ReadGuids = true,
            ReadTransforms = includeTransforms,
            BuildSceneTree = includeTree,
            KeepStreamCatalog = includeCatalog,
        };
        if (maxExpandedPropertyReferences is int limit)
        {
            readerOptions.MaxExpandedPropertyReferences = limit;
        }
        if (maxDecompressedStreamBytes is long streamLimit)
        {
            readerOptions.MaxDecompressedStreamBytes = streamLimit;
        }
        if (maxTotalDecompressedBytes is long totalLimit)
        {
            readerOptions.MaxTotalDecompressedBytes = totalLimit;
        }
        else if (explicitHtmlViewerPath is not null)
        {
            readerOptions.MaxTotalDecompressedBytes = 4L * 1024 * 1024 * 1024;
        }

        if (!multipleInputs && !isDirectory && !isNwf && !isManifest)
        {
            if (!string.IsNullOrEmpty(explicitNwfXmlPath))
            {
                @err.WriteLine("Error: --nwf-xml is only supported for folder and .nwf assembly inputs.");
                return 1;
            }
            if (checkClashes)
            {
                @err.WriteLine("Error: --clashes is only supported for folder and .nwf assembly inputs.");
                return 1;
            }
        }
        else
        {
            foreach (var (flag, value) in new (string, string?)[]
            {
                ("--sets-xml", explicitSetsXmlPath),
                ("--timeliner-csv", explicitTimeLinerCsvPath),
                ("--grids", explicitGridsPath),
                ("--export-grids", explicitExportGridsPath),
            })
            {
                if (!string.IsNullOrEmpty(value))
                {
                    @err.WriteLine($"Error: {flag} is only supported for single-file input, not for folder or .nwf assemblies.");
                    return 1;
                }
            }
        }

        var sw = Stopwatch.StartNew();

        var ifcExportOptions = new NwcIfcExportOptions
        {
            SchemaVersion = ifcSchema,
            ExportTypeObjects = exportIfcTypes,
            WorldCoordinates = worldCoords,
            ExportMaterials = readMaterials,
        };

        int ProcessLoadedAssembly(NwcAssembly preloaded, string displayPath, string? outPath) =>
            ProcessNwfAssembly(
                displayPath, outPath, explicitGlbPath, explicitObjPath, explicitIfcPath, explicitNwcPath,
                explicitBcfPath, explicitViewpointsBcfPath, explicitViewpointsXmlPath, explicitClashHtmlPath, explicitProfilerPath,
                worldCoords, checkClashes, listViewpoints, bvhStats, raycastArg, printReport, indent, ifcExportOptions, sw,
                explicitClashXmlPath, explicitClashBcfPath, explicitNwfXmlPath, clashTolerance, explicitHtmlViewerPath, clashGroupMode, clashRadius,
                explicitTimeLinerXmlPath, linkTimeLiner, explicitClashMatrixJsonPath, explicitClashMatrixMdPath, explicitClashMatrixBcfPath,
                explicitTimeLinerMsProjectPath, explicitTimeLinerPrimaveraPath,
                readerOptions,
                includeTree, stdoutStream, @out, @err, preloadedAssembly: preloaded, explicitScenePath: explicitScenePath, sceneLengthUnit: sceneLengthUnit);

        // Handle multi-model directory assembly and NWF assembly files with the same
        // exit-code mapping as the single-file path: a missing folder or a folder with
        // no models is a level-2 error, anything thrown while reading model data is a
        // data format error (3) — never an unhandled exception with a stack trace.
        try
        {
            if (explicitHtmlViewerPath is not null &&
                (HtmlWouldReplace(inputPath, explicitHtmlViewerPath) ||
                 (outputPath is not null && outputPath != "-" && HtmlConflictsWithOutput(outputPath, explicitHtmlViewerPath)) ||
                 (explicitScenePath is not null && HtmlConflictsWithOutput(explicitScenePath, explicitHtmlViewerPath)) ||
                 explicitInputPaths.Any(path => HtmlWouldReplace(path, explicitHtmlViewerPath))))
            {
                @err.WriteLine("Error: --html-viewer must use a different path from the input and primary output.");
                return 1;
            }
            if (multipleInputs)
            {
                var docs = new List<NwcDocument>(explicitInputPaths.Count);
                var seenInputs = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var path in explicitInputPaths)
                {
                    if (!File.Exists(path))
                    {
                        @err.WriteLine($"Error: Input '{path}' does not exist as a file.");
                        return 2;
                    }
                    if (!path.EndsWith(".nwc", StringComparison.OrdinalIgnoreCase) &&
                        !path.EndsWith(".nwd", StringComparison.OrdinalIgnoreCase))
                    {
                        @err.WriteLine($"Error: Multiple inputs must be .nwc or .nwd files; '{path}' is not supported.");
                        return 1;
                    }
                    if (!seenInputs.Add(Path.GetFullPath(path)))
                    {
                        continue;
                    }
                    try
                    {
                        docs.Add(NwcDocument.Open(path, readerOptions));
                    }
                    catch (InvalidDataException ex)
                    {
                        @err.WriteLine($"Error: File '{path}' is not a valid Navisworks container: {ex.Message}");
                        return 3;
                    }
                }

                return ProcessLoadedAssembly(NwcAssembly.Create("Federation", docs), "Federation", outputPath);
            }

            // A folder whose name ends like a list is read as a folder
            bool isNwl = !isDirectory && inputPath.EndsWith(".nwl", StringComparison.OrdinalIgnoreCase);
            if (isNwl || (!isDirectory && inputPath.EndsWith(".nwf.xml", StringComparison.OrdinalIgnoreCase)))
            {
                // The list or manifest is read before any output is written, so an output naming it would replace it;
                // paths are compared after verbatim prefixes are dropped and links and junctions are followed. The
                // default GLB beside the input is named first, so it is checked like an explicit destination
                if (string.IsNullOrEmpty(explicitScenePath) && explicitHtmlViewerPath is null)
                    outputPath ??= inputPath[..^(isNwl ? ".nwl" : ".nwf.xml").Length] + ".glb";
                string inputFull = CanonicalPath(inputPath);
                var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                // The positional output alone takes "-" for standard output, and as JSON it replaces the directory entry
                // it names, so there a hard link to the input is left as it is; every other writer writes into the file
                string[] replacing = [".bcf", ".bcfzip", ".html", ".htm", ".ifc", ".glb", ".obj", ".nwc"];
                bool positionalJson = outputPath is not null && !replacing.Any(e => outputPath.EndsWith(e, StringComparison.OrdinalIgnoreCase));
                foreach (string? destination in new[]
                {
                    outputPath, explicitScenePath, explicitGlbPath, explicitObjPath, explicitIfcPath, explicitNwcPath, explicitBcfPath,
                    explicitViewpointsBcfPath, explicitViewpointsXmlPath, explicitClashHtmlPath, explicitProfilerPath, explicitClashXmlPath,
                    explicitClashBcfPath, explicitNwfXmlPath, explicitHtmlViewerPath, explicitTimeLinerXmlPath, explicitClashMatrixJsonPath,
                    explicitClashMatrixMdPath, explicitClashMatrixBcfPath, explicitTimeLinerMsProjectPath, explicitTimeLinerPrimaveraPath,
                })
                {
                    bool positional = ReferenceEquals(destination, outputPath);
                    if (string.IsNullOrEmpty(destination) || (positional && destination == "-")) continue;
                    // Also another entry of the same file, such as a hard link, for a writer that writes into the file
                    if (WouldReplace(inputPath, inputFull, destination,
                        entry: (positional && positionalJson) || ReferenceEquals(destination, explicitHtmlViewerPath), pathComparison))
                    {
                        @err.WriteLine($"Error: Output '{destination}' is the input '{inputPath}' and would replace it.");
                        return 1;
                    }

                    // An OBJ export also replaces the material library beside it: --obj whatever its name, and the positional
                    // output when its name selects OBJ
                    bool writesObj = positional ? destination.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) : ReferenceEquals(destination, explicitObjPath);
                    // named as the exporter names it, from the full path, which on Windows drops a dot that ends the name
                    string? materials = writesObj ? Path.ChangeExtension(Path.GetFullPath(destination), ".mtl") : null;
                    if (materials is not null && WouldReplace(inputPath, inputFull, materials, entry: true, pathComparison))
                    {
                        @err.WriteLine($"Error: The material library '{materials}' of output '{destination}' is the input '{inputPath}' and would replace it.");
                        return 1;
                    }
                }

                var manifestAssembly = isNwl
                    ? NwcAssembly.OpenNwl(inputPath, readerOptions)
                    : NwcAssembly.OpenManifest(inputPath, readerOptions);
                if (!printReport)
                {
                    // The report prints these itself; without it a missing model would be silent. A cache that was
                    // passed over or read although older than its source is reported with its own reason, in place of
                    // the generic line for the same entry.
                    var cacheWarnings = manifestAssembly.Diagnostics.Where(d => d.Code.StartsWith("NwfCache", StringComparison.Ordinal)).ToList();
                    foreach (var diagnostic in cacheWarnings)
                    {
                        @err.WriteLine($"Warning: {diagnostic.Message}");
                    }
                    foreach (var xref in manifestAssembly.UnresolvedXRefs)
                    {
                        @err.WriteLine($"Warning: unresolved reference, component model missing: '{xref.EffectivePath}'");
                    }
                    foreach (var xref in manifestAssembly.SkippedXRefs)
                    {
                        if (manifestAssembly.CacheExplainedXRefs.Contains(xref)) continue;
                        @err.WriteLine($"Warning: skipped unsupported reference (not .nwc/.nwd): '{xref.EffectivePath}'");
                    }
                }
                return ProcessLoadedAssembly(manifestAssembly, inputPath, outputPath);
            }

            if (isDirectory)
            {
                return ProcessAssemblyDirectory(
                    inputPath, outputPath, explicitGlbPath, explicitObjPath, explicitIfcPath, explicitNwcPath,
                    explicitBcfPath, explicitViewpointsBcfPath, explicitViewpointsXmlPath, explicitClashHtmlPath, explicitProfilerPath,
                    worldCoords, checkClashes, listViewpoints, bvhStats, raycastArg, printReport, indent, ifcExportOptions, sw,
                    explicitClashXmlPath, explicitClashBcfPath, explicitNwfXmlPath, clashTolerance, explicitHtmlViewerPath, clashGroupMode, clashRadius,
                    explicitTimeLinerXmlPath, linkTimeLiner, explicitClashMatrixJsonPath, explicitClashMatrixMdPath, explicitClashMatrixBcfPath,
                    explicitTimeLinerMsProjectPath, explicitTimeLinerPrimaveraPath,
                    readerOptions,
                    includeTree,
                    stdoutStream, @out, @err, recursiveFolders: recursiveFolders, folderPattern: folderPattern,
                    explicitScenePath: explicitScenePath, sceneLengthUnit: sceneLengthUnit);
            }

            if (inputPath.EndsWith(".nwf", StringComparison.OrdinalIgnoreCase))
            {
                return ProcessNwfAssembly(
                    inputPath, outputPath, explicitGlbPath, explicitObjPath, explicitIfcPath, explicitNwcPath,
                    explicitBcfPath, explicitViewpointsBcfPath, explicitViewpointsXmlPath, explicitClashHtmlPath, explicitProfilerPath,
                    worldCoords, checkClashes, listViewpoints, bvhStats, raycastArg, printReport, indent, ifcExportOptions, sw,
                    explicitClashXmlPath, explicitClashBcfPath, explicitNwfXmlPath, clashTolerance, explicitHtmlViewerPath, clashGroupMode, clashRadius,
                    explicitTimeLinerXmlPath, linkTimeLiner, explicitClashMatrixJsonPath, explicitClashMatrixMdPath, explicitClashMatrixBcfPath,
                    explicitTimeLinerMsProjectPath, explicitTimeLinerPrimaveraPath,
                    readerOptions,
                    includeTree,
                    stdoutStream, @out, @err, explicitScenePath: explicitScenePath, sceneLengthUnit: sceneLengthUnit);
            }
        }
        catch (Exception ex)
        {
            @err.WriteLine($"Error: {ex.Message}");
            return ex is DirectoryNotFoundException or FileNotFoundException ? 2 : 3;
        }

        // Single NWC/NWD document
        bool viewerOnly = outputPath is null && explicitHtmlViewerPath is not null;
        outputPath ??= Path.ChangeExtension(inputPath, ".json");
        string exportTarget = viewerOnly ? explicitHtmlViewerPath! : outputPath;
        TextWriter infoOut = (outputPath == "-") ? @err : @out;

        NwcDocument doc;
        try
        {
            doc = NwcDocument.Open(inputPath, readerOptions);
        }
        catch (InvalidDataException ex)
        {
            @err.WriteLine($"Error: File '{inputPath}' is not a valid Navisworks container: {ex.Message}");
            return 3;
        }
        catch (Exception ex)
        {
            @err.WriteLine($"Error reading '{inputPath}': {ex.Message}");
            return 3;
        }

        if (!string.IsNullOrEmpty(explicitScenePath))
        {
            NwcIO.Scene.NwcSceneResult sceneResult;
            try
            {
                EnsureParentDirectory(explicitScenePath);
                sceneResult = NwcIO.Scene.NwcSceneReader.Read(doc, new NwcIO.Scene.NwcSceneOptions
                {
                    ModelKey = Path.GetFileName(inputPath),
                    LengthUnit = sceneLengthUnit,
                });
                IOScene.SceneJson.Save(sceneResult.Document, explicitScenePath);
            }
            catch (Exception ex)
            {
                @err.WriteLine($"Error writing scene '{explicitScenePath}': {ex.Message}");
                return ex is DirectoryNotFoundException or FileNotFoundException ? 2 : 3;
            }
            foreach (var diagnostic in sceneResult.Diagnostics)
            {
                @err.WriteLine($"Scene {diagnostic.Severity}: {diagnostic.Code}: {diagnostic.Message}");
            }
        }

        bool outputIsIfc = outputPath.EndsWith(".ifc", StringComparison.OrdinalIgnoreCase);
        bool outputIsObj = outputPath.EndsWith(".obj", StringComparison.OrdinalIgnoreCase);
        bool outputIsGlb = outputPath.EndsWith(".glb", StringComparison.OrdinalIgnoreCase);
        bool outputIsBcf = outputPath.EndsWith(".bcf", StringComparison.OrdinalIgnoreCase) || outputPath.EndsWith(".bcfzip", StringComparison.OrdinalIgnoreCase);
        bool outputIsHtml = outputPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || outputPath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
        bool outputIsNwc = outputPath.EndsWith(".nwc", StringComparison.OrdinalIgnoreCase);
        bool outputIsXml = outputPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
        bool outputIsCsv = outputPath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);

        NwcAssembly? singleAssembly = null;
        NwcAssembly GetSingleAssembly() => singleAssembly ??= NwcAssembly.Create(Path.GetFileNameWithoutExtension(inputPath), doc);

        if (!string.IsNullOrEmpty(explicitProfilerPath))
        {
            if (!File.Exists(explicitProfilerPath))
            {
                @err.WriteLine($"Error: Appearance profiler file not found: {explicitProfilerPath}");
                return 2;
            }

            try
            {
                var profiler = Model.Appearance.NwcXmlAppearanceProfilerSerializer.Open(explicitProfilerPath);
                int overridden = doc.ApplyAppearanceProfiler(profiler);
                if (printReport)
                {
                    @err.WriteLine($"Appearance profiler applied: {overridden} elements overridden.");
                }
            }
            catch (Exception ex)
            {
                // Malformed profiler XML (XmlException) or unknown operators (FormatException).
                @err.WriteLine($"Error: Invalid appearance profiler file '{explicitProfilerPath}': {ex.Message}");
                return 3;
            }
        }

        try
        {
            // TimeLiner exchange imports/exports and linking run BEFORE any schedule export,
            // so --timeliner-csv and a .csv primary output see the imported, linked schedule.
            if (!string.IsNullOrEmpty(explicitTimeLinerXmlPath))
            {
                if (File.Exists(explicitTimeLinerXmlPath))
                {
                    doc.ImportTimeLinerXml(explicitTimeLinerXmlPath);
                    if (printReport)
                    {
                        @err.WriteLine($"TimeLiner schedule loaded from XML: '{explicitTimeLinerXmlPath}'.");
                    }
                }
                else
                {
                    EnsureParentDirectory(explicitTimeLinerXmlPath);
                    doc.ExportTimeLinerXml(explicitTimeLinerXmlPath);
                    if (printReport)
                    {
                        @err.WriteLine($"TimeLiner schedule exported to XML: '{explicitTimeLinerXmlPath}'.");
                    }
                }
            }

            if (!string.IsNullOrEmpty(explicitTimeLinerMsProjectPath))
            {
                if (File.Exists(explicitTimeLinerMsProjectPath))
                {
                    doc.ImportTimeLinerMsProject(explicitTimeLinerMsProjectPath);
                    if (printReport)
                    {
                        @err.WriteLine($"TimeLiner schedule loaded from MS Project XML: '{explicitTimeLinerMsProjectPath}'.");
                    }
                }
                else
                {
                    EnsureParentDirectory(explicitTimeLinerMsProjectPath);
                    doc.ExportTimeLinerMsProject(explicitTimeLinerMsProjectPath);
                    if (printReport)
                    {
                        @err.WriteLine($"TimeLiner schedule exported to MS Project XML: '{explicitTimeLinerMsProjectPath}'.");
                    }
                }
            }

            if (!string.IsNullOrEmpty(explicitTimeLinerPrimaveraPath))
            {
                if (File.Exists(explicitTimeLinerPrimaveraPath))
                {
                    doc.ImportTimeLinerPrimavera(explicitTimeLinerPrimaveraPath);
                    if (printReport)
                    {
                        @err.WriteLine($"TimeLiner schedule loaded from Primavera P6 XER: '{explicitTimeLinerPrimaveraPath}'.");
                    }
                }
                else
                {
                    EnsureParentDirectory(explicitTimeLinerPrimaveraPath);
                    doc.ExportTimeLinerPrimavera(explicitTimeLinerPrimaveraPath);
                    if (printReport)
                    {
                        @err.WriteLine($"TimeLiner schedule exported to Primavera P6 XER: '{explicitTimeLinerPrimaveraPath}'.");
                    }
                }
            }

            if (linkTimeLiner && doc.TimeLiner is not null)
            {
                int linked = Model.TimeLiner.NwcTimeLinerLinker.AutoLink(doc.TimeLiner, doc.SelectionSets, doc);
                if (linked == 0 && doc.RootNode is not null)
                {
                    linked = Model.TimeLiner.NwcTimeLinerLinker.LinkByNodeName(doc.TimeLiner, doc.RootNode);
                }
                infoOut.WriteLine($"Linked {linked} TimeLiner tasks to model elements.");
            }

            if (outputIsBcf)
            {
                EnsureParentDirectory(outputPath);
                GetSingleAssembly().SaveBcf(outputPath);
            }
            else if (outputIsHtml)
            {
                EnsureParentDirectory(outputPath);
                GetSingleAssembly().SaveClashReportHtml(outputPath);
            }
            else if (outputIsIfc)
            {
                EnsureParentDirectory(outputPath);
                doc.SaveIfc(outputPath, ifcExportOptions);
            }
            else if (outputIsGlb)
            {
                EnsureParentDirectory(outputPath);
                doc.SaveGlb(outputPath, worldCoords);
            }
            else if (outputIsObj)
            {
                EnsureParentDirectory(outputPath);
                doc.SaveObj(outputPath, worldCoords);
            }
            else if (outputIsNwc)
            {
                EnsureParentDirectory(outputPath);
                doc.Save(outputPath);
            }
            else if (outputIsXml)
            {
                EnsureParentDirectory(outputPath);
                doc.ExportSelectionSetsXml(outputPath);
            }
            else if (outputIsCsv)
            {
                EnsureParentDirectory(outputPath);
                doc.ExportTimeLinerCsv(outputPath);
            }
            else if (!viewerOnly)
            {
                var exportOptions = new NwcJsonExportOptions
                {
                    Indented = indent,
                    IncludeTransforms = includeTransforms,
                    IncludeSceneTree = includeTree,
                    IncludeMeshes = readMeshes,
                    IncludeMaterials = readMaterials,
                    IncludeStreamCatalog = includeCatalog,
                };

                if (outputPath == "-")
                {
                    if (stdoutStream != null)
                    {
                        doc.SaveJson(stdoutStream, exportOptions);
                        stdoutStream.Flush();
                    }
                    else
                    {
                        using var stdout = Console.OpenStandardOutput();
                        doc.SaveJson(stdout, exportOptions);
                        stdout.Flush();
                    }
                }
                else
                {
                    EnsureParentDirectory(outputPath);
                    doc.SaveJson(outputPath, exportOptions);
                }
            }

            if (!string.IsNullOrEmpty(explicitIfcPath))
            {
                EnsureParentDirectory(explicitIfcPath);
                doc.SaveIfc(explicitIfcPath, ifcExportOptions);
            }

            if (!string.IsNullOrEmpty(explicitNwcPath))
            {
                EnsureParentDirectory(explicitNwcPath);
                doc.Save(explicitNwcPath);
            }

            if (!string.IsNullOrEmpty(explicitGlbPath))
            {
                EnsureParentDirectory(explicitGlbPath);
                doc.SaveGlb(explicitGlbPath, worldCoords);
            }

            if (!string.IsNullOrEmpty(explicitObjPath))
            {
                EnsureParentDirectory(explicitObjPath);
                doc.SaveObj(explicitObjPath, worldCoords);
            }

            if (!string.IsNullOrEmpty(explicitBcfPath))
            {
                EnsureParentDirectory(explicitBcfPath);
                GetSingleAssembly().SaveBcf(explicitBcfPath);
            }

            if (!string.IsNullOrEmpty(explicitViewpointsBcfPath))
            {
                EnsureParentDirectory(explicitViewpointsBcfPath);
                doc.SaveViewpointsBcf(explicitViewpointsBcfPath);
            }

            if (!string.IsNullOrEmpty(explicitViewpointsXmlPath))
            {
                EnsureParentDirectory(explicitViewpointsXmlPath);
                doc.SaveViewpointsXml(explicitViewpointsXmlPath);
            }

            if (!string.IsNullOrEmpty(explicitClashHtmlPath))
            {
                EnsureParentDirectory(explicitClashHtmlPath);
                GetSingleAssembly().SaveClashReportHtml(explicitClashHtmlPath);
            }

            if (!string.IsNullOrEmpty(explicitSetsXmlPath))
            {
                EnsureParentDirectory(explicitSetsXmlPath);
                doc.ExportSelectionSetsXml(explicitSetsXmlPath);
            }

            if (!string.IsNullOrEmpty(explicitExportProfilerPath))
            {
                if (doc.AppearanceProfiler is null)
                {
                    @err.WriteLine("Error: Document has no Appearance Profiler rules to export.");
                    return 1;
                }
                EnsureParentDirectory(explicitExportProfilerPath);
                doc.ExportAppearanceProfilerXml(explicitExportProfilerPath);
            }

            if (!string.IsNullOrEmpty(explicitClashXmlPath))
            {
                EnsureParentDirectory(explicitClashXmlPath);
                var test = new Model.Clash.NwcClashTest("Clash Test", Model.Clash.NwcClashTestType.Hard, clashTolerance);
                doc.RunClashDetection(test);
                ApplyClashGrouping(test, clashGroupMode, clashRadius, printReport, @err);
                doc.ExportClashReportXml(explicitClashXmlPath);
                if (printReport)
                {
                    @err.WriteLine($"Clash detection finished: {test.TotalClashCount} clashes ({test.Groups.Count} groups) exported to '{explicitClashXmlPath}'.");
                }
            }

            if (!string.IsNullOrEmpty(explicitClashBcfPath))
            {
                EnsureParentDirectory(explicitClashBcfPath);
                if (doc.ClashTests.Count == 0)
                {
                    var test = new Model.Clash.NwcClashTest("Clash Test", Model.Clash.NwcClashTestType.Hard, clashTolerance);
                    doc.RunClashDetection(test);
                    ApplyClashGrouping(test, clashGroupMode, clashRadius, printReport, @err);
                }
                doc.ExportClashBcf(explicitClashBcfPath);
                if (printReport)
                {
                    @err.WriteLine($"Clash BCF 2.1 exported to '{explicitClashBcfPath}'.");
                }
            }

            if (!string.IsNullOrEmpty(explicitHtmlViewerPath))
            {
                EnsureParentDirectory(explicitHtmlViewerPath);
                CliHtmlViewer.Save(explicitHtmlViewerPath, doc, Path.GetFileName(inputPath), sceneLengthUnit, @err);
            }

            if (!string.IsNullOrEmpty(explicitGridsPath))
            {
                if (!File.Exists(explicitGridsPath))
                {
                    @err.WriteLine($"Error: Grids file '{explicitGridsPath}' not found.");
                    return 2;
                }
                var grids = Model.Grids.NwcGridSystem.LoadXml(explicitGridsPath);
                doc.GridSystem = grids;
                int assigned = doc.AssignGridLocations(grids);
                if (printReport)
                {
                    @err.WriteLine($"Loaded grid system '{grids.Name}' with {grids.Lines.Count} lines. Assigned grid locations to {assigned} clashes.");
                }
            }

            if (!string.IsNullOrEmpty(explicitExportGridsPath))
            {
                EnsureParentDirectory(explicitExportGridsPath);
                var grids = doc.GridSystem ?? doc.ExtractGridSystem();
                grids.SaveXml(explicitExportGridsPath);
                if (printReport)
                {
                    @err.WriteLine($"Exported grid system '{grids.Name}' ({grids.Lines.Count} lines) to '{explicitExportGridsPath}'.");
                }
            }

            if (!string.IsNullOrEmpty(explicitDiffBaseline))
            {
                if (!File.Exists(explicitDiffBaseline))
                {
                    @err.WriteLine($"Error: Baseline file '{explicitDiffBaseline}' not found.");
                    return 2;
                }
                var baseDoc = NwcDocument.Open(explicitDiffBaseline, new NwcReaderOptions
                {
                    BuildSceneTree = includeTree,
                    MaxExpandedPropertyReferences = readerOptions.MaxExpandedPropertyReferences,
                    MaxDecompressedStreamBytes = readerOptions.MaxDecompressedStreamBytes,
                    MaxTotalDecompressedBytes = readerOptions.MaxTotalDecompressedBytes,
                });
                var diffReport = baseDoc.Compare(doc, new Model.Diff.NwcDiffOptions { GeometricTolerance = diffTolerance });

                if (!string.IsNullOrEmpty(explicitDiffJsonPath))
                {
                    EnsureParentDirectory(explicitDiffJsonPath);
                    diffReport.SaveJson(explicitDiffJsonPath);
                    if (printReport)
                    {
                        @err.WriteLine($"Revision diff exported to JSON: '{explicitDiffJsonPath}'.");
                    }
                }

                if (!string.IsNullOrEmpty(explicitDiffBcfPath))
                {
                    EnsureParentDirectory(explicitDiffBcfPath);
                    diffReport.SaveBcf(explicitDiffBcfPath);
                    if (printReport)
                    {
                        @err.WriteLine($"Revision diff exported to BCF 2.1: '{explicitDiffBcfPath}'.");
                    }
                }

                infoOut.WriteLine($"Model Revision Comparison ({diffReport.BaselineName} vs {diffReport.RevisionName}):");
                infoOut.WriteLine($"  Added:     {diffReport.Added.Count}");
                infoOut.WriteLine($"  Deleted:   {diffReport.Deleted.Count}");
                infoOut.WriteLine($"  Modified:  {diffReport.Modified.Count}");
                infoOut.WriteLine($"  Unchanged: {diffReport.Unchanged.Count}");
                infoOut.WriteLine($"  Total:     {diffReport.TotalChangesCount} changes");
            }

            if (!string.IsNullOrEmpty(explicitTimeLinerCsvPath))
            {
                EnsureParentDirectory(explicitTimeLinerCsvPath);
                doc.ExportTimeLinerCsv(explicitTimeLinerCsvPath);
            }

            bool needDocClashMatrix = !string.IsNullOrEmpty(explicitClashMatrixJsonPath) ||
                                      !string.IsNullOrEmpty(explicitClashMatrixMdPath) ||
                                      !string.IsNullOrEmpty(explicitClashMatrixBcfPath);
            if (needDocClashMatrix)
            {
                var singleAss = GetSingleAssembly();
                singleAss.ClashMatrix ??= Model.Clash.NwcClashMatrix.CreateFromAssembly(singleAss);
                singleAss.ClashMatrix.Execute(singleAss);

                if (!string.IsNullOrEmpty(explicitClashMatrixJsonPath))
                {
                    EnsureParentDirectory(explicitClashMatrixJsonPath);
                    singleAss.ExportClashMatrixJson(explicitClashMatrixJsonPath, indent);
                }
                if (!string.IsNullOrEmpty(explicitClashMatrixMdPath))
                {
                    EnsureParentDirectory(explicitClashMatrixMdPath);
                    singleAss.ExportClashMatrixMarkdown(explicitClashMatrixMdPath);
                }
                if (!string.IsNullOrEmpty(explicitClashMatrixBcfPath))
                {
                    EnsureParentDirectory(explicitClashMatrixBcfPath);
                    singleAss.ExportClashMatrixBcf(explicitClashMatrixBcfPath);
                }

                infoOut.WriteLine(singleAss.ClashMatrix.ToMarkdownTable());
            }

            if (!string.IsNullOrEmpty(simulateDateStr))
            {
                if (doc.TimeLiner is null || doc.TimeLiner.Tasks.Count == 0)
                {
                    @err.WriteLine("Notice: Document has no TimeLiner schedule tasks to simulate.");
                }
                else if (DateTimeOffset.TryParse(simulateDateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var simDate))
                {
                    infoOut.WriteLine($"4D TimeLiner Simulation at {simDate:yyyy-MM-dd HH:mm:ss}:");
                    infoOut.WriteLine($"  Overall Progress: {doc.TimeLiner.GetSimulationProgressAt(simDate):P1}");
                    var active = doc.TimeLiner.GetActiveTasksAt(simDate);
                    infoOut.WriteLine($"  Active Tasks ({active.Count}):");
                    foreach (var t in active)
                    {
                        infoOut.WriteLine($"    - [{t.Id}] {t.Name} ({t.TaskType}) from {t.PlannedStart:yyyy-MM-dd} to {t.PlannedEnd:yyyy-MM-dd}");
                    }
                }
                else
                {
                    @err.WriteLine($"Error: Unable to parse simulation date '{simulateDateStr}'. Expected format 'yyyy-MM-dd'.");
                    return 1;
                }
            }
        }
        catch (Exception ex)
        {
            @err.WriteLine($"Error exporting to '{exportTarget}': {ex.Message}");
            return 3;
        }

        // Raycast test if requested
        if (!string.IsNullOrEmpty(raycastArg))
        {
            ExecuteRaycastTest(doc.SpatialIndex, raycastArg, infoOut, @err);
        }

        if (listViewpoints)
        {
            PrintViewpoints(doc.SavedViewpoints, infoOut);
        }

        sw.Stop();

        if (printReport)
        {
            int treeNodeCount = CountNodes(doc.RootNode);
            int totalVertices = doc.Meshes.Sum(m => m.Vertices.Count);
            int totalTriangles = doc.Meshes.Sum(m => m.TriangleCount);

            @err.WriteLine("=== NwcIO Execution Report ===");
            PrintDiagnostics(doc.Diagnostics, @err);
            @err.WriteLine($"Input:            {inputPath}");
            @err.WriteLine($"Source document:  {doc.FileInfo.SourcePath ?? "<unknown>"}");
            @err.WriteLine($"Loader plugin:    {doc.FileInfo.LoaderPlugin ?? "<unknown>"}");
            if (doc.FileInfo.FormatVersion is not null)
            {
                @err.WriteLine($"Format version:   {doc.FileInfo.FormatVersion}");
            }
            @err.WriteLine($"Timestamp:        {doc.FileInfo.SourceTimestampUtc?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? "<unknown>"}");
            @err.WriteLine($"Scene tree nodes: {treeNodeCount}");
            @err.WriteLine($"Property records: {doc.PropertyRecords.Count}");
            @err.WriteLine($"GUIDs:            {doc.Guids.Count}");
            @err.WriteLine($"3D Transforms:    {doc.Transforms.Count}");
            @err.WriteLine($"3D Meshes:        {doc.Meshes.Count}");
            @err.WriteLine($"Vertices:         {totalVertices:N0}");
            @err.WriteLine($"Triangles:        {totalTriangles:N0}");
            @err.WriteLine($"Materials:        {doc.Materials.Count}");
            @err.WriteLine($"Saved viewpoints: {doc.SavedViewpoints.Count}");
            if (doc.SelectionSets.Count > 0)
            {
                @err.WriteLine($"Selection Sets:   {doc.SelectionSets.Count}");
            }
            if (doc.TimeLiner is not null)
            {
                @err.WriteLine($"TimeLiner Tasks:  {doc.TimeLiner.Tasks.Count} (Planned Budget: {doc.TimeLiner.TotalPlannedCost:C0})");
            }
            if (doc.XRefs is not null)
            {
                @err.WriteLine($"XRefs:            {doc.XRefs.References.Count}");
            }
            if (doc.DbCache is not null)
            {
                @err.WriteLine($"DbCache Entries:  {doc.DbCache.Entries.Count}");
            }
            if (bvhStats && doc.Meshes.Count > 0)
            {
                var idx = doc.SpatialIndex;
                @err.WriteLine($"BVH Nodes:        {idx.NodeCount} ({idx.LeafCount} leaves, max depth {idx.MaxDepth})");
                @err.WriteLine($"Bounding box:     {idx.Bounds}");
            }
            @err.WriteLine($"Elapsed:          {sw.ElapsedMilliseconds} ms");
            @err.WriteLine($"Output:           {exportTarget}");
        }
        else
        {
            infoOut.WriteLine(FormattableString.Invariant(
                $"Exported {doc.PropertyRecords.Count} records, {doc.Guids.Count} GUIDs, {doc.Transforms.Count} transforms, {doc.Meshes.Count} meshes, {doc.Materials.Count} materials to '{exportTarget}' in {sw.ElapsedMilliseconds} ms."));
        }

        return 0;
    }

    private static int ProcessAssemblyDirectory(
        string dirPath,
        string? outputPath,
        string? explicitGlbPath,
        string? explicitObjPath,
        string? explicitIfcPath,
        string? explicitNwcPath,
        string? explicitBcfPath,
        string? explicitViewpointsBcfPath,
        string? explicitViewpointsXmlPath,
        string? explicitClashHtmlPath,
        string? explicitProfilerPath,
        bool worldCoords,
        bool checkClashes,
        bool listViewpoints,
        bool bvhStats,
        string? raycastArg,
        bool printReport,
        bool indent,
        NwcIfcExportOptions ifcOptions,
        Stopwatch sw,
        string? explicitClashXmlPath = null,
        string? explicitClashBcfPath = null,
        string? explicitNwfXmlPath = null,
        double clashTolerance = 0.001,
        string? explicitHtmlViewerPath = null,
        string? clashGroupMode = null,
        double clashRadius = 1.0,
        string? explicitTimeLinerXmlPath = null,
        bool linkTimeLiner = false,
        string? explicitClashMatrixJsonPath = null,
        string? explicitClashMatrixMdPath = null,
        string? explicitClashMatrixBcfPath = null,
        string? explicitTimeLinerMsProjectPath = null,
        string? explicitTimeLinerPrimaveraPath = null,
        NwcReaderOptions? readerOptions = null,
        bool includeTree = true,
        Stream? stdoutStream = null,
        TextWriter? outWriter = null,
        TextWriter? errorWriter = null,
        bool recursiveFolders = false,
        string? folderPattern = null,
        string? explicitScenePath = null,
        NwcLengthUnit? sceneLengthUnit = null)
    {
        var @out = outWriter ?? Console.Out;
        var @err = errorWriter ?? Console.Error;
        if (outputPath is null && string.IsNullOrEmpty(explicitScenePath) && explicitHtmlViewerPath is null)
        {
            outputPath = Path.Combine(dirPath, Path.GetFileName(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + "_assembly.glb");
        }

        var patterns = string.IsNullOrWhiteSpace(folderPattern) ? ["*.nwc"] : SplitPatterns(folderPattern);
        var assembly = NwcAssembly.LoadFromDirectory(
            dirPath, patterns, recursiveFolders, readerOptions ?? new NwcReaderOptions { BuildSceneTree = includeTree });
        return ProcessAssembly(
            assembly, dirPath, outputPath, explicitGlbPath, explicitObjPath, explicitIfcPath, explicitNwcPath,
            explicitBcfPath, explicitViewpointsBcfPath, explicitViewpointsXmlPath, explicitClashHtmlPath, explicitProfilerPath,
            worldCoords, checkClashes, listViewpoints, bvhStats, raycastArg, printReport, indent, ifcOptions, sw,
            explicitClashXmlPath, explicitClashBcfPath, explicitNwfXmlPath, clashTolerance, explicitHtmlViewerPath, clashGroupMode, clashRadius,
            explicitTimeLinerXmlPath, linkTimeLiner, explicitClashMatrixJsonPath, explicitClashMatrixMdPath, explicitClashMatrixBcfPath,
            explicitTimeLinerMsProjectPath, explicitTimeLinerPrimaveraPath,
            stdoutStream, @out, @err, isNwf: false, explicitScenePath: explicitScenePath, sceneLengthUnit: sceneLengthUnit);
    }

    private static int ProcessAssembly(
        NwcAssembly assembly,
        string sourceLabel,
        string? outputPath,
        string? explicitGlbPath,
        string? explicitObjPath,
        string? explicitIfcPath,
        string? explicitNwcPath,
        string? explicitBcfPath,
        string? explicitViewpointsBcfPath,
        string? explicitViewpointsXmlPath,
        string? explicitClashHtmlPath,
        string? explicitProfilerPath,
        bool worldCoords,
        bool checkClashes,
        bool listViewpoints,
        bool bvhStats,
        string? raycastArg,
        bool printReport,
        bool indent,
        NwcIfcExportOptions ifcOptions,
        Stopwatch sw,
        string? explicitClashXmlPath = null,
        string? explicitClashBcfPath = null,
        string? explicitNwfXmlPath = null,
        double clashTolerance = 0.001,
        string? explicitHtmlViewerPath = null,
        string? clashGroupMode = null,
        double clashRadius = 1.0,
        string? explicitTimeLinerXmlPath = null,
        bool linkTimeLiner = false,
        string? explicitClashMatrixJsonPath = null,
        string? explicitClashMatrixMdPath = null,
        string? explicitClashMatrixBcfPath = null,
        string? explicitTimeLinerMsProjectPath = null,
        string? explicitTimeLinerPrimaveraPath = null,
        Stream? stdoutStream = null,
        TextWriter? outWriter = null,
        TextWriter? errorWriter = null,
        bool isNwf = true,
        string? explicitScenePath = null,
        NwcLengthUnit? sceneLengthUnit = null)
    {
        var @out = outWriter ?? Console.Out;
        var @err = errorWriter ?? Console.Error;
        TextWriter infoOut = (outputPath == "-") ? @err : @out;
        string? exportTarget = outputPath ?? explicitHtmlViewerPath ?? explicitScenePath;

        if (explicitHtmlViewerPath is not null && assembly.Models.Any(model =>
            model.GetLoadedPath() is { } path && HtmlWouldReplace(path, explicitHtmlViewerPath)))
        {
            @err.WriteLine("Error: --html-viewer must use a different path from every input model.");
            return 1;
        }

        if (!string.IsNullOrEmpty(explicitScenePath) && outputPath is not (null or "" or "-") &&
            string.Equals(Path.GetFullPath(explicitScenePath), Path.GetFullPath(outputPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            @err.WriteLine("Error: --scene and the primary output must use different paths.");
            return 1;
        }

        if (!string.IsNullOrEmpty(explicitTimeLinerXmlPath))
        {
            if (File.Exists(explicitTimeLinerXmlPath))
            {
                assembly.ImportTimeLinerXml(explicitTimeLinerXmlPath);
                if (printReport) @err.WriteLine($"TimeLiner schedule loaded from XML: '{explicitTimeLinerXmlPath}'.");
            }
            else
            {
                EnsureParentDirectory(explicitTimeLinerXmlPath);
                assembly.ExportTimeLinerXml(explicitTimeLinerXmlPath);
                if (printReport) @err.WriteLine($"TimeLiner schedule exported to XML: '{explicitTimeLinerXmlPath}'.");
            }
        }

        if (!string.IsNullOrEmpty(explicitTimeLinerMsProjectPath))
        {
            if (File.Exists(explicitTimeLinerMsProjectPath))
            {
                assembly.ImportTimeLinerMsProject(explicitTimeLinerMsProjectPath);
                if (printReport) @err.WriteLine($"TimeLiner schedule loaded from MS Project XML: '{explicitTimeLinerMsProjectPath}'.");
            }
            else
            {
                EnsureParentDirectory(explicitTimeLinerMsProjectPath);
                assembly.ExportTimeLinerMsProject(explicitTimeLinerMsProjectPath);
                if (printReport) @err.WriteLine($"TimeLiner schedule exported to MS Project XML: '{explicitTimeLinerMsProjectPath}'.");
            }
        }

        if (!string.IsNullOrEmpty(explicitTimeLinerPrimaveraPath))
        {
            if (File.Exists(explicitTimeLinerPrimaveraPath))
            {
                assembly.ImportTimeLinerPrimavera(explicitTimeLinerPrimaveraPath);
                if (printReport) @err.WriteLine($"TimeLiner schedule loaded from Primavera P6 XER: '{explicitTimeLinerPrimaveraPath}'.");
            }
            else
            {
                EnsureParentDirectory(explicitTimeLinerPrimaveraPath);
                assembly.ExportTimeLinerPrimavera(explicitTimeLinerPrimaveraPath);
                if (printReport) @err.WriteLine($"TimeLiner schedule exported to Primavera P6 XER: '{explicitTimeLinerPrimaveraPath}'.");
            }
        }

        if (linkTimeLiner && assembly.TimeLiner is not null)
        {
            int linked = Model.TimeLiner.NwcTimeLinerLinker.AutoLink(assembly.TimeLiner, assembly.SelectionSets);
            infoOut.WriteLine($"Linked {linked} TimeLiner tasks to assembly elements.");
        }

        if (!string.IsNullOrEmpty(explicitProfilerPath))
        {
            if (!File.Exists(explicitProfilerPath))
            {
                @err.WriteLine($"Error: Appearance profiler file not found: {explicitProfilerPath}");
                return 2;
            }
            var profiler = Model.Appearance.NwcXmlAppearanceProfilerSerializer.Open(explicitProfilerPath);
            int overridden = assembly.ApplyAppearanceProfiler(profiler);
            if (printReport)
            {
                @err.WriteLine($"Appearance profiler applied to assembly: {overridden} elements overridden.");
            }
        }

        NwcIO.Scene.NwcSceneResult? sceneResult = null;
        if (!string.IsNullOrEmpty(explicitScenePath))
        {
            try
            {
                EnsureParentDirectory(explicitScenePath);
                sceneResult = NwcIO.Scene.NwcSceneReader.Read(assembly, new NwcIO.Scene.NwcSceneOptions
                {
                    LengthUnit = sceneLengthUnit,
                });
                IOScene.SceneJson.Save(sceneResult.Document, explicitScenePath);
            }
            catch (Exception ex)
            {
                @err.WriteLine($"Error writing scene '{explicitScenePath}': {ex.Message}");
                return ex is DirectoryNotFoundException or FileNotFoundException ? 2 : 3;
            }
            foreach (var diagnostic in sceneResult.Diagnostics)
            {
                @err.WriteLine($"Scene {diagnostic.Severity}: {diagnostic.Code}: {diagnostic.Message}");
            }
        }

        IReadOnlyList<NwcClash>? clashes = null;
        bool needClashes = checkClashes ||
            !string.IsNullOrEmpty(explicitBcfPath) ||
            !string.IsNullOrEmpty(explicitClashHtmlPath) ||
            outputPath?.EndsWith(".bcf", StringComparison.OrdinalIgnoreCase) == true ||
            outputPath?.EndsWith(".bcfzip", StringComparison.OrdinalIgnoreCase) == true ||
            outputPath?.EndsWith(".html", StringComparison.OrdinalIgnoreCase) == true ||
            outputPath?.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) == true;

        if (needClashes)
        {
            clashes = assembly.FindClashes(clashTolerance);
        }

        if (outputPath is not null)
        {
            if (outputPath.EndsWith(".bcf", StringComparison.OrdinalIgnoreCase) || outputPath.EndsWith(".bcfzip", StringComparison.OrdinalIgnoreCase))
            {
                EnsureParentDirectory(outputPath);
                assembly.SaveBcf(outputPath, clashes);
            }
            else if (outputPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || outputPath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            {
                EnsureParentDirectory(outputPath);
                assembly.SaveClashReportHtml(outputPath, clashes);
            }
            else if (outputPath.EndsWith(".ifc", StringComparison.OrdinalIgnoreCase))
            {
                EnsureParentDirectory(outputPath);
                assembly.SaveIfc(outputPath, ifcOptions);
            }
            else if (outputPath.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
            {
                EnsureParentDirectory(outputPath);
                assembly.SaveGlb(outputPath, worldCoords);
            }
            else if (outputPath.EndsWith(".obj", StringComparison.OrdinalIgnoreCase))
            {
                EnsureParentDirectory(outputPath);
                assembly.SaveObj(outputPath, worldCoords);
            }
            else if (outputPath.EndsWith(".nwc", StringComparison.OrdinalIgnoreCase))
            {
                EnsureParentDirectory(outputPath);
                assembly.SaveNwc(outputPath);
            }
            else if (outputPath == "-")
            {
                if (stdoutStream != null)
                {
                    assembly.SaveJson(stdoutStream, new NwcJsonExportOptions { Indented = indent });
                    stdoutStream.Flush();
                }
                else
                {
                    using var stdout = Console.OpenStandardOutput();
                    assembly.SaveJson(stdout, new NwcJsonExportOptions { Indented = indent });
                    stdout.Flush();
                }
            }
            else
            {
                EnsureParentDirectory(outputPath);
                assembly.SaveJson(outputPath, new NwcJsonExportOptions { Indented = indent });
            }
        }

        if (!string.IsNullOrEmpty(explicitIfcPath)) { EnsureParentDirectory(explicitIfcPath); assembly.SaveIfc(explicitIfcPath, ifcOptions); }
        if (!string.IsNullOrEmpty(explicitNwcPath))
        {
            EnsureParentDirectory(explicitNwcPath);
            assembly.SaveNwc(explicitNwcPath);
        }
        if (!string.IsNullOrEmpty(explicitGlbPath)) { EnsureParentDirectory(explicitGlbPath); assembly.SaveGlb(explicitGlbPath, worldCoords); }
        if (!string.IsNullOrEmpty(explicitObjPath)) { EnsureParentDirectory(explicitObjPath); assembly.SaveObj(explicitObjPath, worldCoords); }
        if (!string.IsNullOrEmpty(explicitBcfPath)) { EnsureParentDirectory(explicitBcfPath); assembly.SaveBcf(explicitBcfPath, clashes); }
        if (!string.IsNullOrEmpty(explicitViewpointsBcfPath)) { EnsureParentDirectory(explicitViewpointsBcfPath); assembly.SaveViewpointsBcf(explicitViewpointsBcfPath); }
        if (!string.IsNullOrEmpty(explicitViewpointsXmlPath)) { EnsureParentDirectory(explicitViewpointsXmlPath); assembly.SaveViewpointsXml(explicitViewpointsXmlPath); }
        if (!string.IsNullOrEmpty(explicitClashHtmlPath)) { EnsureParentDirectory(explicitClashHtmlPath); assembly.SaveClashReportHtml(explicitClashHtmlPath, clashes); }
        if (!string.IsNullOrEmpty(explicitClashXmlPath))
        {
            EnsureParentDirectory(explicitClashXmlPath);
            var test = assembly.RunClashDetection("Federated Clash Test", clashTolerance);
            ApplyClashGrouping(test, clashGroupMode, clashRadius, printReport, @err);
            assembly.ExportClashReportXml(explicitClashXmlPath);
        }
        if (!string.IsNullOrEmpty(explicitClashBcfPath))
        {
            EnsureParentDirectory(explicitClashBcfPath);
            if (assembly.ClashTests.Count == 0)
            {
                var test = assembly.RunClashDetection("Federated Clash Test", clashTolerance);
                ApplyClashGrouping(test, clashGroupMode, clashRadius, printReport, @err);
            }
            assembly.ExportClashBcf(explicitClashBcfPath);
        }
        if (!string.IsNullOrEmpty(explicitHtmlViewerPath))
        {
            EnsureParentDirectory(explicitHtmlViewerPath);
            CliHtmlViewer.Save(explicitHtmlViewerPath, assembly, sceneLengthUnit, @err);
        }
        if (!string.IsNullOrEmpty(explicitNwfXmlPath))
        {
            EnsureParentDirectory(explicitNwfXmlPath);
            assembly.SaveNwf(explicitNwfXmlPath);
        }

        bool needMatrix = !string.IsNullOrEmpty(explicitClashMatrixJsonPath) ||
                          !string.IsNullOrEmpty(explicitClashMatrixMdPath) ||
                          !string.IsNullOrEmpty(explicitClashMatrixBcfPath);

        if (needMatrix)
        {
            assembly.ClashMatrix ??= Model.Clash.NwcClashMatrix.CreateFromAssembly(assembly);
            assembly.ClashMatrix.Execute(assembly);

            if (!string.IsNullOrEmpty(explicitClashMatrixJsonPath))
            {
                EnsureParentDirectory(explicitClashMatrixJsonPath);
                assembly.ExportClashMatrixJson(explicitClashMatrixJsonPath, indent);
                if (printReport) @err.WriteLine($"Clash matrix exported to JSON: '{explicitClashMatrixJsonPath}'.");
            }
            if (!string.IsNullOrEmpty(explicitClashMatrixMdPath))
            {
                EnsureParentDirectory(explicitClashMatrixMdPath);
                assembly.ExportClashMatrixMarkdown(explicitClashMatrixMdPath);
                if (printReport) @err.WriteLine($"Clash matrix summary exported to Markdown: '{explicitClashMatrixMdPath}'.");
            }
            if (!string.IsNullOrEmpty(explicitClashMatrixBcfPath))
            {
                EnsureParentDirectory(explicitClashMatrixBcfPath);
                assembly.ExportClashMatrixBcf(explicitClashMatrixBcfPath);
                if (printReport) @err.WriteLine($"Clash matrix conflicts exported to BCF 2.1: '{explicitClashMatrixBcfPath}'.");
            }

            infoOut.WriteLine(assembly.ClashMatrix.ToMarkdownTable());
        }

        if (!string.IsNullOrEmpty(raycastArg))
        {
            ExecuteRaycastTest(assembly.SpatialIndex, raycastArg, infoOut, @err, assembly);
        }

        if (listViewpoints)
        {
            PrintViewpoints(assembly.SavedViewpoints, infoOut);
        }

        sw.Stop();

        if (printReport)
        {
            @err.WriteLine(isNwf ? "=== NwcIO NWF Assembly Report ===" : "=== NwcIO Assembly Report ===");
            PrintDiagnostics(assembly.Diagnostics, @err);
            if (isNwf)
            {
                @err.WriteLine($"NWF File:         {sourceLabel}");
                // Models[0] is the .nwf document itself; report the component files separately.
                @err.WriteLine($"Loaded Models:    {assembly.Models.Count} (component files: {assembly.Models.Count - 1})");
            }
            else
            {
                @err.WriteLine($"Assembly:         {assembly.Name}");
                @err.WriteLine($"Models:           {assembly.Models.Count}");
            }
            @err.WriteLine($"Total Meshes:     {assembly.AllMeshes.Count}");
            @err.WriteLine($"Total Materials:  {assembly.AllMaterials.Count}");
            @err.WriteLine($"Saved viewpoints: {assembly.SavedViewpoints.Count}");
            @err.WriteLine($"Bounding Box:     {assembly.BoundingBox}");
            if (bvhStats)
            {
                var idx = assembly.SpatialIndex;
                @err.WriteLine($"BVH Nodes:        {idx.NodeCount} ({idx.LeafCount} leaves, max depth {idx.MaxDepth})");
            }
            foreach (var xref in assembly.UnresolvedXRefs)
            {
                @err.WriteLine($"Warning: unresolved reference, component model missing: '{xref.EffectivePath}'");
            }
            foreach (var xref in assembly.SkippedXRefs)
            {
                // A reference whose cache says why it was left out is listed with that reason under the diagnostics
                if (assembly.CacheExplainedXRefs.Contains(xref)) continue;
                @err.WriteLine($"Warning: skipped unsupported reference (not .nwc/.nwd): '{xref.EffectivePath}'");
            }
            if (clashes is not null)
            {
                @err.WriteLine($"Clashes Detected: {clashes.Count}");
            }
            @err.WriteLine($"Elapsed:          {sw.ElapsedMilliseconds} ms");
            @err.WriteLine($"Output:           {exportTarget}");
        }
        else if (outputPath is null && sceneResult is not null)
        {
            infoOut.WriteLine(FormattableString.Invariant(
                $"IOScene exported to '{explicitScenePath}' in {sw.ElapsedMilliseconds} ms (models: {sceneResult.Document.Models.Count}, geometries: {sceneResult.GeometryCount}, instances: {sceneResult.InstanceCount})."));
        }
        else
        {
            infoOut.WriteLine(FormattableString.Invariant(
                $"{(isNwf ? "NWF Assembly" : "Assembly")} '{assembly.Name}': {assembly.Models.Count} models, {assembly.AllMeshes.Count} meshes, {assembly.AllMaterials.Count} materials exported to '{exportTarget}' in {sw.ElapsedMilliseconds} ms."));
        }

        return 0;
    }

    private static int ProcessNwfAssembly(
        string nwfPath,
        string? outputPath,
        string? explicitGlbPath,
        string? explicitObjPath,
        string? explicitIfcPath,
        string? explicitNwcPath,
        string? explicitBcfPath,
        string? explicitViewpointsBcfPath,
        string? explicitViewpointsXmlPath,
        string? explicitClashHtmlPath,
        string? explicitProfilerPath,
        bool worldCoords,
        bool checkClashes,
        bool listViewpoints,
        bool bvhStats,
        string? raycastArg,
        bool printReport,
        bool indent,
        NwcIfcExportOptions ifcOptions,
        Stopwatch sw,
        string? explicitClashXmlPath = null,
        string? explicitClashBcfPath = null,
        string? explicitNwfXmlPath = null,
        double clashTolerance = 0.001,
        string? explicitHtmlViewerPath = null,
        string? clashGroupMode = null,
        double clashRadius = 1.0,
        string? explicitTimeLinerXmlPath = null,
        bool linkTimeLiner = false,
        string? explicitClashMatrixJsonPath = null,
        string? explicitClashMatrixMdPath = null,
        string? explicitClashMatrixBcfPath = null,
        string? explicitTimeLinerMsProjectPath = null,
        string? explicitTimeLinerPrimaveraPath = null,
        NwcReaderOptions? readerOptions = null,
        bool includeTree = true,
        Stream? stdoutStream = null,
        TextWriter? outWriter = null,
        TextWriter? errorWriter = null,
        NwcAssembly? preloadedAssembly = null,
        string? explicitScenePath = null,
        NwcLengthUnit? sceneLengthUnit = null)
    {
        var @out = outWriter ?? Console.Out;
        var @err = errorWriter ?? Console.Error;
        if (outputPath is null && string.IsNullOrEmpty(explicitScenePath) && explicitHtmlViewerPath is null)
        {
            outputPath = Path.ChangeExtension(nwfPath, ".glb");
        }

        var assembly = preloadedAssembly ?? NwcAssembly.OpenNwf(nwfPath, readerOptions ?? new NwcReaderOptions { BuildSceneTree = includeTree });
        return ProcessAssembly(
            assembly, nwfPath, outputPath, explicitGlbPath, explicitObjPath, explicitIfcPath, explicitNwcPath,
            explicitBcfPath, explicitViewpointsBcfPath, explicitViewpointsXmlPath, explicitClashHtmlPath, explicitProfilerPath,
            worldCoords, checkClashes, listViewpoints, bvhStats, raycastArg, printReport, indent, ifcOptions, sw,
            explicitClashXmlPath, explicitClashBcfPath, explicitNwfXmlPath, clashTolerance, explicitHtmlViewerPath, clashGroupMode, clashRadius,
            explicitTimeLinerXmlPath, linkTimeLiner, explicitClashMatrixJsonPath, explicitClashMatrixMdPath, explicitClashMatrixBcfPath,
            explicitTimeLinerMsProjectPath, explicitTimeLinerPrimaveraPath,
            stdoutStream, @out, @err, isNwf: preloadedAssembly is null, explicitScenePath: explicitScenePath, sceneLengthUnit: sceneLengthUnit);
    }

    private static string[] SplitPatterns(string patterns) =>
        patterns.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void PrintViewpoints(IReadOnlyList<NwcSavedViewpoint> viewpoints, TextWriter? writer = null)
    {
        var @out = writer ?? Console.Out;
        @out.WriteLine($"=== Saved Viewpoints ({viewpoints.Count}) ===");
        if (viewpoints.Count == 0)
        {
            @out.WriteLine("No saved viewpoints found.");
            return;
        }

        for (int i = 0; i < viewpoints.Count; i++)
        {
            var vp = viewpoints[i];
            var cam = vp.Camera;
            @out.WriteLine(FormattableString.Invariant(
                $"[{i + 1}] \"{vp.Name}\" ({cam.Projection}) Pos: {cam.Position} Dir: {cam.Direction} Up: {cam.Up} Target: {cam.Target} FOV: {cam.FieldOfView:F1}° FocalDist: {cam.FocalDistance:F2}"));
            if (vp.Comments.Count > 0)
            {
                @out.WriteLine($"     Comments: {string.Join("; ", vp.Comments)}");
            }
        }
    }

    private static void ExecuteRaycastTest(
        NwcSpatialIndex index,
        string coords,
        TextWriter? writer = null,
        TextWriter? errWriter = null,
        NwcAssembly? assembly = null)
    {
        var @out = writer ?? Console.Out;
        var @err = errWriter ?? Console.Error;
        var parts = coords.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6 ||
            !double.TryParse(parts[0], CultureInfo.InvariantCulture, out double ox) ||
            !double.TryParse(parts[1], CultureInfo.InvariantCulture, out double oy) ||
            !double.TryParse(parts[2], CultureInfo.InvariantCulture, out double oz) ||
            !double.TryParse(parts[3], CultureInfo.InvariantCulture, out double dx) ||
            !double.TryParse(parts[4], CultureInfo.InvariantCulture, out double dy) ||
            !double.TryParse(parts[5], CultureInfo.InvariantCulture, out double dz))
        {
            @err.WriteLine($"Warning: Invalid raycast format '{coords}'. Expected: ox,oy,oz,dx,dy,dz");
            return;
        }

        var origin = new Vector3d(ox, oy, oz);
        var dir = new Vector3d(dx, dy, dz);

        if (index.Raycast(origin, dir, out var hit))
        {
            string? modelLabel = assembly is null ? null : GetModelLabel(assembly, hit.Mesh);
            string modelSuffix = modelLabel is null ? string.Empty : FormattableString.Invariant($", Model={modelLabel}");
            @out.WriteLine(FormattableString.Invariant(
                $"Raycast HIT at distance {hit.Distance:F3}: Point={hit.Point}, Normal={hit.Normal}, MeshId={hit.Mesh.Id}, Triangle={hit.TriangleIndex}{modelSuffix}"));
        }
        else
        {
            @out.WriteLine("Raycast MISS: no intersecting surface found along the ray.");
        }
    }

    private static string? GetModelLabel(NwcAssembly assembly, NwcMesh mesh)
    {
        int modelIndex = assembly.GetModelIndex(mesh);
        if (modelIndex < 0)
        {
            return null;
        }

        var model = assembly.Models[modelIndex];
        string modelName = Path.GetFileNameWithoutExtension(model.FileInfo.SourcePath ?? string.Empty);
        if (string.IsNullOrEmpty(modelName))
        {
            modelName = $"Model_{modelIndex + 1}";
        }
        return $"M{modelIndex + 1}_{modelName}";
    }

    private static void ApplyClashGrouping(Model.Clash.NwcClashTest test, string? mode, double radius, bool printReport, TextWriter? errWriter = null)
    {
        var @err = errWriter ?? Console.Error;
        if (string.IsNullOrEmpty(mode)) return;
        int grps = 0;
        if (mode.Equals("proximity", StringComparison.OrdinalIgnoreCase))
        {
            grps = Model.Clash.NwcClashGrouper.GroupByProximity(test, radius);
        }
        else if (mode.Equals("element", StringComparison.OrdinalIgnoreCase))
        {
            grps = Model.Clash.NwcClashGrouper.GroupByPrimaryElement(test);
        }
        else if (mode.Equals("grid", StringComparison.OrdinalIgnoreCase))
        {
            grps = Model.Clash.NwcClashGrouper.GroupByGrid(test);
        }
        else if (mode.Equals("layer", StringComparison.OrdinalIgnoreCase))
        {
            grps = Model.Clash.NwcClashGrouper.GroupByLayer(test);
        }
        if (printReport && grps > 0)
        {
            @err.WriteLine($"Grouped clashes into {grps} groups using mode '{mode}'.");
        }
    }

    /// <summary>The path with every symbolic link or junction along it followed, so two spellings of one directory entry
    /// compare equal. On Windows a verbatim or device spelling of a drive or share path is read as that path, a volume
    /// path keeps its namespace, and a path on a drive is spelled through the volume the drive names, so a drive letter
    /// and the volume's own name compare equal too. A distinct hard link stays a distinct entry.</summary>
    internal static string CanonicalPath(string path, int depth = 0)
    {
        // .NET folds a ".." in a path as it is spelled before it reads or writes, so the path is folded first; on Linux and
        // macOS a ".." in a link's target then leaves the folder the link led to, so it is resolved one name at a time
        if (!OperatingSystem.IsWindows()) return Resolved(Path.GetFullPath(path), leaf: true, depth);
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) full = WithoutDevicePrefix(full);

        if (depth > 8) return full;
        string root = Path.GetPathRoot(full) ?? "";
        string current = root;
        var parts = full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            current = Path.Join(current, parts[i]);
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    // The target's own folders may be links too
                    current = CanonicalPath(target.FullName, depth + 1);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A part that cannot be inspected is compared as it is spelled
            }
        }

        if (OperatingSystem.IsWindows() && current.Length >= 3 && char.IsAsciiLetter(current[0]) && current[1] == ':' && current[2] == '\\' &&
            FileSystemEntry.VolumeName(current[..3]) is { } name)
        {
            current = name + current[3..];
        }

        return current;
    }

    /// <summary>Whether writing a destination would replace the input: never for a destination that does not exist,
    /// which is a new entry whatever the case rules of its folder; by identity where the file system gives both, the
    /// directory entry for a writer that replaces it (<paramref name="entry"/>) and the file for any other; and by the
    /// canonical path where it does not.</summary>
    internal static bool WouldReplace(string input, string inputFull, string destination, bool entry, StringComparison pathComparison)
    {
        // A writer that writes into the file through AtomicFileWriter (IFC, GLB, OBJ, NWC) follows a link at the
        // destination to its final target with any ".." in it folded as spelled, which can be another file than the one
        // the system reaches through the link. The check is applied to every in-place destination on purpose: a writer
        // that opens the link with File.Create reaches the other file, so refusing it loses nothing
        if (!entry && WriterTarget(destination) is { } written &&
            (string.Equals(CanonicalPath(written), inputFull, pathComparison) || IsSameFile(input, written)))
            return true;
        if (!File.Exists(destination) && !Directory.Exists(destination)) return false;
        bool identified = FileIdentity(input) is not null && FileIdentity(destination) is not null;
        if (!entry)
            return identified ? IsSameFile(input, destination) : string.Equals(CanonicalPath(destination), inputFull, pathComparison);

        // A writer that replaces the entry it names replaces the input's own entry, any link the input goes through, or
        // the entry the list is read from; another hard link to that file is another entry and is left as it is
        var entries = InputEntries(input);
        string named = EntryPath(destination);
        for (int i = 0; i < entries.Count - 1; i++)
        {
            if (string.Equals(entries[i], named, pathComparison)) return true;
        }

        string read = entries[^1];
        if (identified && FileIdentity(read) is not null) return IsSameEntry(read, destination);
        // Where the entry read cannot be identified, compared by its path and by the file
        return string.Equals(read, named, pathComparison) || string.Equals(CanonicalPath(destination), inputFull, pathComparison) ||
            (identified && IsSameFile(input, destination));
    }

    /// <summary>Where a writer that writes into the file puts a destination that is a symbolic link: its final target as
    /// <see cref="FileSystemInfo.ResolveLinkTarget"/> spells it; null for a destination that is not a link.</summary>
    private static string? WriterTarget(string destination)
    {
        try
        {
            var info = new FileInfo(Path.GetFullPath(destination));
            return info.LinkTarget is null ? null : info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The directory entries a path goes through to the file it reads: the path itself, each symbolic link it
    /// names in turn, and last the entry that is read, each spelled by <see cref="EntryPath"/>.</summary>
    internal static List<string> InputEntries(string path)
    {
        var entries = new List<string>();
        string current = EntryPath(path);
        for (int hop = 0; hop < 40; hop++)
        {
            entries.Add(current);
            string? target;
            try
            {
                target = new FileInfo(current).LinkTarget;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            if (target is null) break;
            // A relative target is read from the folder the link is in
            current = EntryPath(Path.IsPathRooted(target) ? target : Path.Join(Path.GetDirectoryName(current), target), linkTarget: true);
        }

        return entries;
    }

    /// <summary>A directory entry spelled by its resolved folder and its own name, so a link to a folder on the way is
    /// followed but the entry itself is not. A path as it is spelled has its ".." folded first, as .NET does before it
    /// opens it; a link's <paramref name="linkTarget"/> is read as the system reads it, a link at a time.</summary>
    internal static string EntryPath(string path, bool linkTarget = false)
    {
        if (!OperatingSystem.IsWindows()) return Resolved(linkTarget ? path : Path.GetFullPath(path), leaf: false, 0);
        string full = Path.GetFullPath(path);
        string? folder = Path.GetDirectoryName(full);
        return folder is null ? CanonicalPath(full) : Path.Join(CanonicalPath(folder), Path.GetFileName(full));
    }

    /// <summary>On Linux and macOS, a path resolved one name at a time as the system reads it: a link is followed where it
    /// stands, so a "..", in the path or in a link's target, leaves the folder the link led to; the last name is followed
    /// only with <paramref name="leaf"/>.</summary>
    private static string Resolved(string path, bool leaf, int depth)
    {
        if (!Path.IsPathRooted(path)) path = Path.Join(Directory.GetCurrentDirectory(), path);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string current = "/";
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part == ".") continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? "/";
                continue;
            }

            current = Path.Join(current, part);
            if ((i == parts.Length - 1 && !leaf) || depth > 40) continue;
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget is { } target)
                {
                    current = Resolved(target.StartsWith('/') ? target : Path.Join(Path.GetDirectoryName(current), target), leaf: true, depth + 1);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A part that cannot be inspected is kept as it is spelled
            }
        }

        return current;
    }

    /// <summary>Whether two existing paths name one file, such as two hard links to it, by the file's identity: its volume
    /// and file index on Windows, its device and inode on Linux and macOS. False where the identity cannot be read.</summary>
    internal static bool IsSameFile(string first, string second) =>
        FileIdentity(first) is { } a && FileIdentity(second) is { } b && a.Device == b.Device && a.File == b.File;

    /// <summary>Whether two existing paths name one directory entry, however each is spelled (a share and a drive letter,
    /// a substituted drive and its folder): the same file with a single link, or with several, the same name in the same
    /// folder, the folder told by its identity too. A writer that replaces the entry it names keeps another link to the
    /// file as it is, but not the entry itself.</summary>
    internal static bool IsSameEntry(string first, string second)
    {
        if (FileIdentity(first) is not { } a || FileIdentity(second) is not { } b || a.Device != b.Device || a.File != b.File)
            return false;
        if (a.Links <= 1) return true;
        // The names of the entries themselves, so a short 8.3 spelling reads as the long name it stands for; names the file
        // system gave are compared exactly, since a case-sensitive folder holds names that differ only in case
        var (nameA, storedA) = FileSystemEntry.StoredEntryName(first);
        var (nameB, storedB) = FileSystemEntry.StoredEntryName(second);
        var comparison = storedA && storedB ? StringComparison.Ordinal
            : OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(nameA, nameB, comparison)) return false;
        // The same name in two folders that are one folder, or in folders whose identity cannot be read
        var folderA = FileIdentity(Path.GetDirectoryName(Path.GetFullPath(first)) ?? first);
        var folderB = FileIdentity(Path.GetDirectoryName(Path.GetFullPath(second)) ?? second);
        return folderA is null || folderB is null || (folderA.Value.Device == folderB.Value.Device && folderA.Value.File == folderB.Value.File);
    }

    /// <summary>The identity of an existing file or folder and the file's number of links.</summary>
    internal static (ulong Device, ulong File, ulong Links)? FileIdentity(string path) => FileSystemEntry.Identity(path);

    /// <summary>A verbatim or device spelling of a drive path (<c>\\?\C:\</c>) or of a share (<c>\\?\UNC\</c>) as the
    /// ordinary path; any other device path, such as a volume's own name, is already fully qualified and is kept, in
    /// the verbatim form.</summary>
    internal static string WithoutDevicePrefix(string full)
    {
        if (!full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\.\", StringComparison.Ordinal)) return full;
        string rest = full[4..];
        // Only where the ordinary spelling names the same entry: a verbatim path keeps a trailing dot or space that the
        // ordinary one drops, so then it names another file
        string? ordinary = rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + rest[4..]
            : rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' ? rest : null;
        if (ordinary is not null && Path.GetFullPath(ordinary) == ordinary) return ordinary;
        return @"\\?\" + rest;
    }

    private static void PrintDiagnostics(IReadOnlyList<NwcDiagnostic> diagnostics, TextWriter err)
    {
        // Unresolved and skipped references already have their own "Warning:" lines in the NWF report.
        var shown = diagnostics.Where(d => d.Code is not ("NwfUnresolvedXref" or "NwfSkippedXref")).ToList();
        if (shown.Count == 0)
        {
            return;
        }

        err.WriteLine($"Diagnostics:      {shown.Count}");
        foreach (var diagnostic in shown)
        {
            err.WriteLine($"  [{diagnostic.Severity}] {diagnostic.Code}: {diagnostic.Message}");
        }
    }

    private static void EnsureParentDirectory(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The packed viewer moves a completed file over the destination entry rather than truncating its contents.
    private static bool HtmlWouldReplace(string input, string destination) =>
        WouldReplace(input, CanonicalPath(input), destination, entry: true, PathComparison);

    private static bool HtmlConflictsWithOutput(string other, string destination) =>
        string.Equals(EntryPath(other), EntryPath(destination), PathComparison) || HtmlWouldReplace(other, destination);

    private static int CountNodes(NwcNode? node)
    {
        if (node is null)
        {
            return 0;
        }

        int count = 1;
        foreach (var child in node.Children)
        {
            count += CountNodes(child);
        }

        return count;
    }

    private static bool TryParseSceneLengthUnit(string value, out NwcLengthUnit unit)
    {
        switch (value.ToLowerInvariant())
        {
            case "ft":
            case "feet":
                unit = NwcLengthUnit.Feet;
                return true;
            case "m":
            case "meter":
            case "meters":
            case "metre":
            case "metres":
                unit = NwcLengthUnit.Meters;
                return true;
            case "cm":
            case "centimeter":
            case "centimeters":
            case "centimetre":
            case "centimetres":
                unit = NwcLengthUnit.Centimeters;
                return true;
            case "mm":
            case "millimeter":
            case "millimeters":
            case "millimetre":
            case "millimetres":
                unit = NwcLengthUnit.Millimeters;
                return true;
            default:
                unit = NwcLengthUnit.Unknown;
                return false;
        }
    }

    private static bool TryConsumeValue(string[] args, ref int i, string optionName, out string value, TextWriter? err = null)
    {
        if (i + 1 >= args.Length || IsOption(args[i + 1]))
        {
            (err ?? Console.Error).WriteLine($"Error: Missing argument for {optionName}.");
            value = string.Empty;
            return false;
        }
        value = args[++i];
        return true;
    }

    private static bool IsOption(string token)
    {
        token = token.TrimStart();
        if (token == "-")
        {
            return false;
        }
        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            return true;
        }
        if (token.StartsWith('-'))
        {
            // A signed numeric literal or coordinate tuple (e.g. -1, -0.5, -.5, -1,0.25,1,1,0,-1) is a value, not a switch
            if (token.Length > 1 && (char.IsAsciiDigit(token[1]) || token[1] == '.'))
            {
                return false;
            }
            return true;
        }
        return false;
    }
}
