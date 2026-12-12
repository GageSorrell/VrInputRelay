// (c) 2026 Gage Sorrell. Licensed under the MIT License.

using UnrealBuildTool;

public class QuestInputForwarder : ModuleRules
{
	public QuestInputForwarder(ReadOnlyTargetRules Target) : base(Target)
	{
		PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
		PublicDependencyModuleNames.Add("Core");

		bool bEnabled = Target.Platform == UnrealTargetPlatform.Win64 &&
			(Target.Configuration == UnrealTargetConfiguration.Debug ||
			 Target.Configuration == UnrealTargetConfiguration.DebugGame ||
			 Target.Configuration == UnrealTargetConfiguration.Development);
		PublicDefinitions.Add($"QUEST_INPUT_FORWARDER_ENABLED={(bEnabled ? 1 : 0)}");
		if (bEnabled)
		{
			PrivateDependencyModuleNames.Add("Json");
			PublicSystemLibraries.Add("Advapi32.lib");
		}
	}
}
