"""核对具名标准目录与冻结声明数据，生成可复核的来源和摘要记录，不读取上游实现代码。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """输入字节摘要用于检测标准数据或本项目声明发生变化。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def verify_identifiers():
    """逐项校验状态、节点、属性、秩与掩码；只有显式更新时写入正式来源清单。"""
    parser = argparse.ArgumentParser(description="Verify source-generated OPC UA identifier declarations.")
    parser.add_argument("--update", action="store_true", help="Write the verified source manifest.")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    reference = root.parent / "opencode" / "UA-.NETStandard"
    design = reference / "tools" / "Opc.Ua.SourceGeneration.Core" / "Design"
    inputs = [design / "Status Codes.csv", design / "StandardTypes.csv", design / "Attributes.csv"]
    rows = []
    for path in inputs:
        with path.open(encoding="utf-8-sig", newline="") as stream:
            rows.append(list(csv.reader(stream)))
    status = {"Good": 0, "Uncertain": 0x40000000, "Bad": 0x80000000}
    for row in rows[0]:
        severity = {"Good": 0, "Uncertain": 0x40000000, "Bad": 0x80000000}[row[0].split("_", 1)[0]]
        status[row[0].replace("_", "")] = severity | (int(row[1]) << 16)
    nodes = {row[0].replace("_", ""): (row[0], int(row[1])) for row in rows[1]}
    attributes = {row[0]: int(row[1]) for row in rows[2]}
    aliases = {
        "NamespaceArray": "ServerNamespaceArray",
        "ServerArray": "ServerServerArray",
        "ServerStatusState": "ServerServerStatusState",
        "ServerStatus": "ServerServerStatus",
        "ServerServiceLevel": "ServerServiceLevel",
        "ServerCapabilities": "ServerServerCapabilities",
        "ServerCapabilitiesMinSupportedSampleRate": "ServerServerCapabilitiesMinSupportedSampleRate",
        "ServerCapabilitiesMaxHistoryContinuationPoints": "ServerServerCapabilitiesMaxHistoryContinuationPoints",
        "ServerCapabilitiesAggregateFunctions": "ServerServerCapabilitiesAggregateFunctions",
        "ServerDiagnostics": "ServerServerDiagnostics",
        "ServerDiagnosticsSummary": "ServerServerDiagnosticsServerDiagnosticsSummary",
        "ServerDiagnosticsEnabledFlag": "ServerServerDiagnosticsEnabledFlag",
        "SessionsDiagnosticsSummary": "ServerServerDiagnosticsSessionsDiagnosticsSummary",
        "SessionDiagnosticsArray": "ServerServerDiagnosticsSessionsDiagnosticsSummarySessionDiagnosticsArray",
        "SessionSecurityDiagnosticsArray": "ServerServerDiagnosticsSessionsDiagnosticsSummarySessionSecurityDiagnosticsArray",
        "SubscriptionDiagnosticsArray": "ServerServerDiagnosticsSubscriptionDiagnosticsArray",
        "SamplingIntervalDiagnosticsArray": "ServerServerDiagnosticsSamplingIntervalDiagnosticsArray",
    }
    # 状态实例、构建信息及类型字段来自同一冻结目录，各自身份保持独立。
    for field in ("StartTime", "CurrentTime", "BuildInfo", "SecondsTillShutdown", "ShutdownReason"):
        aliases["ServerStatus" + field] = "ServerServerStatus" + field
    for field in ("ProductUri", "ManufacturerName", "ProductName", "SoftwareVersion", "BuildNumber", "BuildDate"):
        aliases["ServerStatusBuildInfo" + field] = "ServerServerStatusBuildInfo" + field
    # 标准能力实例在Server下，与同名变量/对象类型的字段身份不同。
    for field in ("ServerProfileArray", "LocaleIdArray", "MaxBrowseContinuationPoints", "MaxQueryContinuationPoints", "MaxArrayLength",
                  "MaxStringLength", "MaxByteStringLength", "MaxSessions", "MaxSubscriptions", "MaxMonitoredItems", "MaxSubscriptionsPerSession",
                  "MaxSelectClauseParameters", "MaxWhereClauseParameters", "MaxMonitoredItemsPerSubscription", "MaxMonitoredItemsQueueSize", "OperationLimits"):
        aliases["ServerCapabilities" + field] = "ServerServerCapabilities" + field
    for field in ("MaxNodesPerRead", "MaxNodesPerWrite", "MaxNodesPerMethodCall", "MaxNodesPerBrowse", "MaxNodesPerRegisterNodes",
                  "MaxNodesPerTranslateBrowsePathsToNodeIds", "MaxNodesPerNodeManagement", "MaxMonitoredItemsPerCall", "MaxNodesPerHistoryReadData",
                  "MaxNodesPerHistoryReadEvents", "MaxNodesPerHistoryUpdateData", "MaxNodesPerHistoryUpdateEvents"):
        aliases["ServerCapabilitiesOperationLimits" + field] = "ServerServerCapabilitiesOperationLimits" + field
    # 汇总实例与变量类型有独立的标准身份，只展开已声明的具名字段。
    for field in ("ServerViewCount", "CurrentSessionCount", "CumulatedSessionCount", "SecurityRejectedSessionCount",
                  "RejectedSessionCount", "SessionTimeoutCount", "SessionAbortCount", "PublishingIntervalCount",
                  "CurrentSubscriptionCount", "CumulatedSubscriptionCount", "SecurityRejectedRequestsCount", "RejectedRequestsCount"):
        aliases["ServerDiagnosticsSummary" + field] = "ServerServerDiagnosticsServerDiagnosticsSummary" + field
    declarations = root / "schema" / "StandardIdentifiers.xml"
    document = ET.parse(declarations).getroot()
    fixed = {
        "UaValueRanks": {"ScalarOrOneDimension": -3, "Any": -2, "Scalar": -1, "OneOrMoreDimensions": 0, "OneDimension": 1, "TwoDimensions": 2},
        "UaStatusCodeMasks": {"BadSeverity": 0x80000000, "Severity": 0xC0000000, "CodeBits": 0xFFFF0000, "DataValueInfoType": 0x0400, "Overflow": 0x0080,
                              "HistorianBits": 0x001F, "HistorianInterpolated": 0x0002, "HistorianExtraData": 0x0008,
                              "HistorianCalculated": 0x0001, "HistorianPartial": 0x0004, "HistorianMultipleValues": 0x0010},
        "UaBrowseResultMasks": {"ReferenceTypeId": 1, "IsForward": 2, "NodeClass": 4, "BrowseName": 8, "DisplayName": 16, "TypeDefinition": 32, "All": 63},
        "UaExtensionObjectEncodings": {"None": 0, "Binary": 1, "Xml": 2, "Json": 3},
    }
    entries = []
    for group in document:
        group_name = group.attrib["Name"]
        for declaration in group:
            name = declaration.attrib["Name"]
            value = int(declaration.attrib["Value"], 0)
            if group_name == "UaStatusCodes":
                expected = status[name]
                source = "Status Codes.csv" if name not in {"Good", "Uncertain", "Bad"} else "OPC UA Part 4: StatusCode severity"
                source_name = name
            elif group_name == "UaNodeIds":
                source_name, expected = nodes[aliases.get(name, name)]
                source = "StandardTypes.csv"
            elif group_name == "UaAttributeIds":
                expected = attributes[name]
                source = "Attributes.csv"
                source_name = name
            else:
                expected = fixed[group_name][name]
                source = "OPC UA Parts 3/4/6: ValueRank, StatusCode severity, BrowseResultMask"
                source_name = name
                if group_name == "UaExtensionObjectEncodings":
                    source = "Local text-only retention marker; forbidden in UA Binary" if name == "Json" else "OPC UA Part 6: ExtensionObject encoding byte"
            if value != expected:
                raise ValueError(f"Incorrect standard identifier: {group_name}.{name}: {value} != {expected}")
            entries.append({"catalog": group_name, "name": name, "value": value, "source": source, "sourceName": source_name})
    manifest = {
        "referenceCommit": document.attrib["ReferenceCommit"],
        "inputs": [{"path": path.relative_to(reference).as_posix(), "sha256": digest(path)} for path in inputs],
        "declarations": declarations.relative_to(root).as_posix(),
        "declarationsSha256": digest(declarations),
        "codeImported": False,
        "entries": entries,
    }
    destination = root / "docs" / "baseline" / "standard-identifiers.json"
    if args.update:
        destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not destination.exists() or json.loads(destination.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The identifier source manifest is absent or stale; review changes before using --update.")
    print(f"Verified {len(entries)} identifiers from frozen declarations; codeImported=false.")


if __name__ == "__main__":
    verify_identifiers()
