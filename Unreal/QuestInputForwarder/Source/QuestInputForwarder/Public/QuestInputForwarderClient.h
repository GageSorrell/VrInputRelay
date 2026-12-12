/**
 *
 *
 * @module VrInputRelay/QuestInputForwarder/Public/QuestInputForwarderClient
 *
 * @file      QuestInputForwarderClient.h
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

// (c) 2026 Gage Sorrell. Licensed under the MIT License.

#pragma once

#include "CoreMinimal.h"

#if QUEST_INPUT_FORWARDER_ENABLED

#include "Async/Future.h"
#include "Containers/Ticker.h"

class FJsonObject;
class FQuestInputForwarderPipe;
class FRunnableThread;
struct FQuestInputForwarderMessage;

enum class EQuestInputForwarderConnection : uint8
{
	Disconnected,
	Connecting,
	Connected
};

struct FQuestInputForwarderHeadsetInfo
{
	FString Id;
	FString Name;
	FString Readiness;
	bool bPaired = false;
	bool bConnected = false;
	bool bSelected = false;
};

struct FQuestInputForwarderStatus
{
	EQuestInputForwarderConnection Connection = EQuestInputForwarderConnection::Disconnected;
	bool bHasState = false;
	bool bHasHeadsets = false;
	bool bSessionActive = false;
	bool bDiscoverable = false;
	FString SelectedDeviceId;
	FString Advertising;
	FString Origin;
	FString Reason;
	TArray<FQuestInputForwarderHeadsetInfo> Headsets;
};

struct FQuestInputForwarderReply
{
	bool bOk = false;
	FString Error;
	TSharedPtr<FJsonObject> Result;
};

/**
 * Shared control-pipe client. Call its methods and read its cache on the game thread.
 * Futures resolve and delegates fire there as well. Never wait on a future on that thread.
 */
class QUESTINPUTFORWARDER_API FQuestInputForwarderClient : public TSharedFromThis<FQuestInputForwarderClient>
{
public:
	explicit FQuestInputForwarderClient(FString InPipeName = TEXT("\\\\.\\pipe\\QuestInputForwarder.Control"));
	~FQuestInputForwarderClient();

	void Observe();
	void EnsureApp(const FString& AppPathOverride);
	void RefreshHeadsets();
	void SelectHeadset(const FString& DeviceId);
	TFuture<FQuestInputForwarderReply> Request(const FString& Command, const FString& DeviceId = {});
	void Shutdown();

	const FQuestInputForwarderStatus& GetStatus() const { return Status; }

	DECLARE_MULTICAST_DELEGATE(FStatusChanged);
	DECLARE_MULTICAST_DELEGATE_OneParam(FFailure, const FString&);
	FStatusChanged OnStatusChanged;
	FFailure OnFailure;

private:
	friend class FQuestInputForwarderPipe;

	struct FPendingRequest
	{
		TPromise<FQuestInputForwarderReply> Promise;
		TUniqueFunction<void(const FQuestInputForwarderReply&)> OnReply;
		double Deadline = 0;
	};

	TFuture<FQuestInputForwarderReply> Send(const FString& Command, const FString& DeviceId,
		TUniqueFunction<void(const FQuestInputForwarderReply&)> OnReply = {});
	void SetConnection(EQuestInputForwarderConnection Connection, uint64 Generation);
	void Receive(uint64 Generation, FQuestInputForwarderMessage Message);
	void UpdateState(const FJsonObject& Object);
	void UpdateHeadsets(const FJsonObject& Object);
	void OrderHeadsets();
	void RequestStatus();
	void ReportFailure(const FString& Error);
	void FinishLaunch(const FString& Error);
	bool Tick(float DeltaTime);
	void FailPending(const FString& Error);

	FString PipeName;
	TUniquePtr<FQuestInputForwarderPipe> Pipe;
	TUniquePtr<FRunnableThread> Thread;
	FTSTicker::FDelegateHandle Ticker;
	FQuestInputForwarderStatus Status;
	TMap<int32, FPendingRequest> Pending;
	int32 NextId = 0;
	uint64 Generation = 0;
	uint64 StateRevision = 0;
	double LaunchDeadline = 0;
	bool bRefreshing = false;
	bool bRefreshAgain = false;
	bool bReportedProtocolMismatch = false;
	bool bStopped = false;
};

#endif
