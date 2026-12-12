// (c) 2026 Gage Sorrell. Licensed under the MIT License.

using UnrealBuildTool;

public class QuestInputForwarderEditor : ModuleRules
{
	public QuestInputForwarderEditor(ReadOnlyTargetRules Target) : base(Target)
	{
		PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
		PrivateDependencyModuleNames.AddRange(new string[]
		{
			"Core",
			"CoreUObject",
			"DeveloperSettings",
			"LevelEditor",
			"QuestInputForwarder",
			"Slate",
			"SlateCore"
		});
	}
}
