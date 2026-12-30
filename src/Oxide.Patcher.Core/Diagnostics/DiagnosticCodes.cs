namespace Oxide.Patcher.Diagnostics;

/// <summary>
/// Diagnostic codes. Ranges: <c>OXP1xxx</c> model and files, <c>OXP2xxx</c> assemblies,
/// <c>OXP3xxx</c> patching, <c>OXP4xxx</c> verification, <c>OXP5xxx</c> review.
/// </summary>
public static class DiagnosticCodes
{
    /// <summary>
    /// The project file is not syntactically valid JSON; no project is returned (model and files).
    /// </summary>
    public const string MalformedJson = "OXP1001";

    /// <summary>
    /// The project file is valid JSON but not the shape of a project (model and files).
    /// </summary>
    public const string InvalidProjectFile = "OXP1002";

    /// <summary>
    /// A manifest entry is unusable and is skipped (model and files).
    /// </summary>
    public const string InvalidManifest = "OXP1003";

    /// <summary>
    /// A hook entry is unusable (unknown type, missing or wrongly typed property) and is skipped (model and files).
    /// </summary>
    public const string InvalidHook = "OXP1004";

    /// <summary>
    /// A property holds a number or name that is not a member of its enumeration; the entry is skipped (model and files).
    /// </summary>
    public const string InvalidEnumValue = "OXP1005";

    /// <summary>
    /// A hook uses the retired <c>ModifyRefArg</c> return behaviour and is skipped (model and files).
    /// </summary>
    public const string RetiredReturnBehavior = "OXP1006";

    /// <summary>
    /// A hook names a base hook that does not exist in its assembly (model and files).
    /// </summary>
    public const string MissingBaseHook = "OXP1007";

    /// <summary>
    /// Several hooks of one assembly share a name; in a legacy v1 file the later ones are renamed, in a v2 file they are skipped (model and files).
    /// </summary>
    public const string DuplicateHookName = "OXP1008";

    /// <summary>
    /// A modifier entry is unusable and is skipped (model and files).
    /// </summary>
    public const string InvalidModifier = "OXP1009";

    /// <summary>
    /// A new-field entry is unusable and is skipped (model and files).
    /// </summary>
    public const string InvalidField = "OXP1010";

    /// <summary>
    /// The target directory of a project does not exist on this machine; loading continues (model and files).
    /// </summary>
    public const string TargetDirectoryMissing = "OXP1011";

    /// <summary>
    /// A file declares a schema version newer than this tool understands; it is not read (model and files).
    /// </summary>
    public const string UnsupportedSchema = "OXP1012";

    /// <summary>
    /// A project or layer file does not exist (model and files).
    /// </summary>
    public const string FileNotFound = "OXP1013";

    /// <summary>
    /// A project or layer file exists but could not be read, for example because it is a directory or locked (model and files).
    /// </summary>
    public const string FileUnreadable = "OXP1014";

    /// <summary>
    /// A v2 file holds several hooks with the same stored id; the later ones are skipped (model and files).
    /// </summary>
    public const string DuplicateHookId = "OXP1015";

    /// <summary>
    /// A layer path of a project file resolves outside the project folder; the layer is loaded, but only trust it if you trust the project file (Warning, model and files).
    /// </summary>
    public const string LayerPathOutsideProject = "OXP1016";

    /// <summary>
    /// A layer path or the target directory of a project file is a network or device path; a layer entry is kept but not loaded, and a target
    /// directory is kept but not checked for existence, unless <c>ProjectLoadOptions.AllowNetworkLayerPaths</c> is set (Warning, model and files).
    /// </summary>
    public const string NetworkLayerPathRefused = "OXP1017";

    /// <summary>
    /// A hook is left out of an exported legacy v1 <c>.opj</c> because the file could not make the old patcher do with it what the project does (Warning, model and files).
    /// </summary>
    public const string LegacyExportHookSkipped = "OXP1018";

    /// <summary>
    /// A clone is in an exported legacy v1 <c>.opj</c> without the link to its base hook, because the old patcher would mishandle the link; both hooks are
    /// in the file and patch what they patch in the project (Info, model and files).
    /// </summary>
    public const string LegacyExportCloneUnlinked = "OXP1019";

    /// <summary>
    /// A target assembly file does not exist in the input folder, or its name is not a valid relative file name (assemblies).
    /// </summary>
    public const string AssemblyMissing = "OXP2001";

    /// <summary>
    /// An assembly file, or its <c>_Original</c> copy, exists but is not a readable .NET assembly (assemblies).
    /// </summary>
    public const string AssemblyUnreadable = "OXP2002";

    /// <summary>
    /// The pristine <c>_Original</c> copy of an assembly could not be written; the assembly is not used (assemblies).
    /// </summary>
    public const string OriginalCopyFailed = "OXP2003";

    /// <summary>
    /// An assembly already contains Oxide calls and no pristine <c>_Original</c> copy exists, so it
    /// is not patched a second time (assemblies).
    /// </summary>
    public const string AssemblyAlreadyPatched = "OXP2201";

    /// <summary>
    /// X.dll has no Oxide calls but differs from X_Original.dll (and, in a patch run, from what the run produces): a newer game build, or patched output without Oxide calls; the original is still used (assemblies).
    /// </summary>
    public const string OriginalMayBeStale = "OXP2202";

    /// <summary>
    /// Hooks from different layers inject at the same position of the same method; both are kept (layer merge).
    /// </summary>
    public const string SamePositionConflict = "OXP1101";

    /// <summary>
    /// A higher layer disables a hook that no lower layer has any more, so the override has nothing to act on (layer merge).
    /// </summary>
    public const string OverrideOfMissingHook = "OXP1102";

    /// <summary>
    /// A hook names a base hook that is not in the merged hook set of its assembly; the hook is kept (layer merge).
    /// </summary>
    public const string MissingBaseHookName = "OXP1103";

    /// <summary>
    /// Hooks name each other as base hook in a cycle; no order can put a base before its clone (layer merge).
    /// </summary>
    public const string BaseHookCycle = "OXP1104";

    /// <summary>
    /// One layer holds several hooks with the same identity; only the one with the lowest order is used (layer merge).
    /// </summary>
    public const string DuplicateHookInLayer = "OXP1105";

    /// <summary>
    /// A higher-layer hook whose stored id no lower layer has was matched by its (assembly, <c>Name</c>) to a lower-layer hook: the id
    /// changed because the signature changed (a v1 file recomputes ids from the full signature); it overrides or disables that hook (layer merge).
    /// </summary>
    public const string HookMatchedByName = "OXP1106";

    /// <summary>
    /// Several effective hooks of one assembly share a <c>Name</c> after the merge; only the one from the highest layer is kept (layer merge).
    /// </summary>
    public const string DuplicateEffectiveHookName = "OXP1107";

    /// <summary>
    /// A token of a Simple hook's argument string is not part of the argument string language (patching).
    /// </summary>
    public const string InvalidArgumentToken = "OXP3001";

    /// <summary>
    /// The return mapping after <c>=&gt;</c> in an argument string is not <c>lN</c>, <c>aN</c>, <c>ret</c> or <c>return</c> (patching).
    /// </summary>
    public const string InvalidReturnMapping = "OXP3002";

    /// <summary>
    /// A hook's injection index is outside the method body (patching).
    /// </summary>
    public const string InjectionIndexOutOfRange = "OXP3003";

    /// <summary>
    /// Oxide.Core is not available, or has no usable <c>Oxide.Core.Interface.CallHook</c>, so a hook that needs it cannot be applied (patching).
    /// </summary>
    public const string OxideCoreUnavailable = "OXP3004";

    /// <summary>
    /// No <c>CallHook</c> or <c>CallDeprecatedHook</c> overload fits the number of arguments of a hook (patching).
    /// </summary>
    public const string CallHookOverloadMissing = "OXP3005";

    /// <summary>
    /// An argument names a parameter, local variable or member that does not exist (patching).
    /// </summary>
    public const string InvalidArgumentReference = "OXP3006";

    /// <summary>
    /// An <c>rN</c> argument names an instruction that is not a call returning a value; the argument becomes null (patching).
    /// </summary>
    public const string InvalidCallsite = "OXP3007";

    /// <summary>
    /// A type or assembly a hook needs could not be resolved (patching).
    /// </summary>
    public const string ReferenceResolutionFailed = "OXP3008";

    /// <summary>
    /// A hook uses a configuration the patcher no longer supports or that cannot be applied to its method (patching).
    /// </summary>
    public const string UnsupportedHookConfiguration = "OXP3009";

    /// <summary>
    /// A hook failed because of an unexpected error in the patcher itself, not because of its input; please report it (patching).
    /// </summary>
    public const string InternalError = "OXP3010";

    /// <summary>
    /// A hook is injected at an instruction that a switch table points at, so the switch skips it, or at the edge of an exception block where it never runs, a finally block runs early or .NET cannot run the method (patching).
    /// </summary>
    public const string InjectionAtJumpTarget = "OXP3011";

    /// <summary>
    /// A Modify hook names an IL opcode that does not exist (patching).
    /// </summary>
    public const string UnknownOpCode = "OXP3012";

    /// <summary>
    /// An instruction of a Modify hook has a missing or malformed operand, or one that does not fit its opcode (patching).
    /// </summary>
    public const string InvalidInstructionOperand = "OXP3013";

    /// <summary>
    /// An operand of a Modify hook points at an instruction, local variable or parameter that is not there, or at one the hook removes (patching).
    /// </summary>
    public const string OperandTargetUnreachable = "OXP3014";

    /// <summary>
    /// The remove count of a Modify hook is negative, reaches the last instruction of the method, or cuts into a try block so the whole block would be removed (patching).
    /// </summary>
    public const string InvalidRemoveCount = "OXP3015";

    /// <summary>
    /// A Modify hook removes more instructions than it inserts and code elsewhere jumped to one of the removed instructions that has no inserted counterpart; it now runs the start of the hook's code instead (patching).
    /// </summary>
    public const string RemovedJumpTargetWithoutReplacement = "OXP3016";

    /// <summary>
    /// The type, field, method or property a modifier changes is not in the assembly (or its recorded exposure or parameters no longer match, or several members match), so the modifier is not applied (patching).
    /// </summary>
    public const string ModifierTargetMissing = "OXP3017";

    /// <summary>
    /// A flagged hook, a hook whose base hook (or a base further up its chain) is flagged, a flagged modifier or a flagged new field is ignored until the flag is resolved (patching).
    /// </summary>
    public const string FlaggedItemIgnored = "OXP3018";

    /// <summary>
    /// The exposure lists of a modifier are too short for its kind of target, so the modifier is not applied (patching).
    /// </summary>
    public const string InvalidModifierExposure = "OXP3019";

    /// <summary>
    /// The type of a new field is empty, malformed or cannot be found, so the field is not added (patching).
    /// </summary>
    public const string FieldTypeUnresolved = "OXP3020";

    /// <summary>
    /// The type a new field is added to is not in the assembly, so the field is not added (patching).
    /// </summary>
    public const string FieldTargetTypeMissing = "OXP3021";

    /// <summary>
    /// The type of a new field already has a field of that name: the same type is reported and skipped, another type fails the field (patching).
    /// </summary>
    public const string FieldAlreadyExists = "OXP3022";

    /// <summary>
    /// The type or method a hook is on is not in the assembly (or several methods match its signature), so the hook fails (patching).
    /// </summary>
    public const string HookMethodMissing = "OXP3023";

    /// <summary>
    /// A hook is on a method without a body (abstract, interface, <c>extern</c>, P/Invoke or runtime-implemented) or whose body cannot be read, so the hook fails (patching).
    /// </summary>
    public const string HookMethodHasNoBody = "OXP3024";

    /// <summary>
    /// No applier is registered for a hook's kind, so the hook is skipped (patching).
    /// </summary>
    public const string NoApplierForHookKind = "OXP3025";

    /// <summary>
    /// A hook's base hook was not applied (it failed, was skipped, or comes after it in a cycle), so the hook, which builds on it, fails too (patching).
    /// </summary>
    public const string BaseHookNotApplied = "OXP3026";

    /// <summary>
    /// A hook left a return inside a finally, fault or filter block, where it cannot be moved out; the IL is invalid and CoreCLR rejects it (patching).
    /// </summary>
    public const string UnmovableProtectedReturn = "OXP3027";

    /// <summary>
    /// A patched assembly could not be serialised or written; what was written in that run is put back where possible (patching).
    /// </summary>
    public const string OutputWriteFailed = "OXP3028";

    /// <summary>
    /// The output subdirectory is not a relative folder inside the output location, so nothing is written (patching).
    /// </summary>
    public const string InvalidOutputSubdirectory = "OXP3029";

    /// <summary>
    /// With verification on, ILVerify found errors in a hooked method that the unpatched method does not have; the method gets its original body back and its hooks fail (patching).
    /// </summary>
    public const string VerifierRejectedMethod = "OXP3030";

    /// <summary>
    /// With verification on, a hooked method could not be verified (a reference ILVerify cannot load, or an error inside ILVerify), or was only
    /// partially verified (its unpatched version already has errors, so ILVerify may not have looked at all of it); its hooks are kept (patching).
    /// </summary>
    public const string MethodNotVerified = "OXP3031";

    /// <summary>
    /// With verification on, a method whose hooks were rolled back still has errors its unpatched version does not have, so something other than its hooks (a modifier) made it invalid (patching).
    /// </summary>
    public const string VerifierErrorsRemainAfterRollback = "OXP3032";

    /// <summary>
    /// The run wrote nothing, because it would have replaced a file that may be a newer game build and that was not allowed (<see cref="Oxide.Patcher.Patching.Models.PatchOptions.RefuseStaleOriginals"/>) (patching).
    /// </summary>
    public const string StaleOriginalWriteRefused = "OXP3033";

    /// <summary>
    /// The C# code of a hook has an error (patching).
    /// </summary>
    public const string SnippetDoesNotCompile = "OXP3034";

    /// <summary>
    /// The C# code of a hook, or its place in the method, is of a kind that cannot be woven into a game method (patching).
    /// </summary>
    public const string SnippetNotSupported = "OXP3035";

    /// <summary>
    /// A local the C# code of a hook uses is not where the hook says, or has another type (patching).
    /// </summary>
    public const string SnippetLocalMoved = "OXP3036";

    /// <summary>
    /// The C# code of a hook uses locals of a method that changed since the hook was made; they have the right number and type, but may be other variables (patching).
    /// </summary>
    public const string SnippetLocalsUnchecked = "OXP3037";

    /// <summary>
    /// A hook's method still resolves but its stored return type differs from the current one; informational, the hook is not flagged (verification).
    /// </summary>
    public const string HookReturnTypeChanged = "OXP4001";

    /// <summary>
    /// A hook builds on a base hook that is flagged, so the patch engine skips it as well (verification).
    /// </summary>
    public const string HookBaseFlagged = "OXP4002";

    /// <summary>
    /// An assembly was not verified because it is unreadable or already patched with no pristine copy; nothing in it is flagged (verification).
    /// </summary>
    public const string AssemblyNotVerified = "OXP4003";

    /// <summary>
    /// The body of a hooked method could not be read (corrupt metadata), so its hash was not checked (verification).
    /// </summary>
    public const string MethodBodyUnreadable = "OXP4004";

    /// <summary>
    /// A hook has no stored body hash, so its method body cannot be compared and the hook is never flagged for a changed body (verification).
    /// </summary>
    public const string HookWithoutHash = "OXP4005";

    /// <summary>
    /// New fields of an Oxide.Core type were not checked because Oxide.Core is not in the input folder; they are not flagged, but not verified either (verification).
    /// </summary>
    public const string FieldsNotChecked = "OXP4006";

    /// <summary>
    /// An assembly is not reviewed because its <c>X_Original.dll</c> may be stale (a new <c>X.dll</c> without Oxide calls sits beside it); its hooks would be compared with the old build (review).
    /// </summary>
    public const string ReviewRefusedStaleOriginal = "OXP5001";

    /// <summary>
    /// An assembly was reviewed against its new <c>X.dll</c> with <c>X_Original.dll</c> as the old build; replace the pristine copy before patching (review).
    /// </summary>
    public const string ReviewedAgainstCurrentAssembly = "OXP5002";

    /// <summary>
    /// A hook gets no context fingerprint: its body no longer has the stored hash, its index is outside the body, or an earlier hook of its method could not be replayed (review).
    /// </summary>
    public const string FingerprintNotStamped = "OXP5003";

    /// <summary>
    /// A hook's stored context fingerprint is not in a format this tool reads; it is treated as missing (review).
    /// </summary>
    public const string InvalidContextFingerprint = "OXP5004";

    /// <summary>
    /// A hook could not be reviewed because its method body could not be read or replayed (review).
    /// </summary>
    public const string HookNotReviewable = "OXP5005";
}
