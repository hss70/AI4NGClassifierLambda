"""Package the reviewed Classifier API and preview CREATE or UPDATE. Never execute."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import zipfile
import uuid

ACCOUNT = "748752133403"
REGION = "eu-west-2"
STACK = "AI4NG-ClassifierApi-prod"
BUCKET = f"ai4ng-prod-sam-artifacts-{ACCOUNT}"
TEMPLATE_SHA256 = "284962514b993d27bad7ba27285464ac4449a8458a2dcb7df1b051e8c4e871b2"
RESOURCES = {
    "ClassifierLambdaLogGroup": "AWS::Logs::LogGroup",
    "ClassifierLambdaRole": "AWS::IAM::Role",
    "ClassifierLambda": "AWS::Lambda::Function",
    "ClassifierIntegration": "AWS::ApiGatewayV2::Integration",
    "GetClassifiersRoute": "AWS::ApiGatewayV2::Route",
    "GetClassifierByIdRoute": "AWS::ApiGatewayV2::Route",
    "GetGraphsForClassifierRoute": "AWS::ApiGatewayV2::Route",
    "GetClassifierBySessionRoute": "AWS::ApiGatewayV2::Route",
    "GetGraphsForSessionRoute": "AWS::ApiGatewayV2::Route",
    "GetGraphDataForSessionRoute": "AWS::ApiGatewayV2::Route",
    "GetGraphNamesForSessionRoute": "AWS::ApiGatewayV2::Route",
    "GetGraphByNameForSessionRoute": "AWS::ApiGatewayV2::Route",
    "GetGraphDataByNameForSessionRoute": "AWS::ApiGatewayV2::Route",
    "GetMvepClassifiersRoute": "AWS::ApiGatewayV2::Route",
    "GetMvepClassifierByIdRoute": "AWS::ApiGatewayV2::Route",
    "GetMvepClassifierBySessionRoute": "AWS::ApiGatewayV2::Route",
    "LambdaInvokePermission": "AWS::Lambda::Permission",
}

def require(ok, message):
    if not ok:
        raise RuntimeError(message)

def invoke(*args):
    return subprocess.run(["aws", *args, "--region", REGION, "--output", "json",
                           "--no-cli-pager"], capture_output=True, text=True)

def aws(*args):
    p = invoke(*args)
    require(p.returncode == 0, p.stderr.strip())
    return json.loads(p.stdout or "{}")

def stack_type():
    response = invoke("cloudformation", "describe-stacks", "--stack-name", STACK)
    if response.returncode:
        require("ValidationError" in response.stderr and "does not exist" in response.stderr,
                response.stderr.strip())
        return "CREATE"
    stack = json.loads(response.stdout)["Stacks"][0]
    require(not stack.get("RoleARN"), "Unexpected CloudFormation role; review before deploying.")
    require(stack["StackStatus"] in ("CREATE_COMPLETE", "UPDATE_COMPLETE", "UPDATE_ROLLBACK_COMPLETE"),
            f"Stack not stable: {stack['StackStatus']}. Review any previous CREATE preview.")
    params = {x["ParameterKey"]: x["ParameterValue"] for x in stack["Parameters"]}
    require(params == {"Environment": "prod", "DeploymentTarget": "bath"},
            "Unexpected stack parameters.")
    return "UPDATE"

def validate_changes(result, kind):
    changes = result["Changes"]
    seen = set()
    for entry in changes:
        rc = entry["ResourceChange"]
        name, typ = rc["LogicalResourceId"], rc["ResourceType"]
        print("Preview:", name, rc["Action"], rc.get("Replacement"), rc.get("Scope"), flush=True)
        require(name in RESOURCES and RESOURCES[name] == typ and name not in seen,
                "Unexpected or duplicate resource: " + name)
        seen.add(name)
        if kind == "CREATE":
            require(rc["Action"] == "Add", "CREATE must only add resources.")
        else:
            require(name == "ClassifierLambda" and rc["Action"] == "Modify"
                    and rc.get("Replacement") == "False",
                    "UPDATE is not a code-only in-place Lambda change. Review separately.")
            details = rc.get("Details", [])
            require(details and all(d.get("Target", {}).get("Name") == "Code" for d in details),
                    "Lambda UPDATE contains an unexpected property change.")
    if kind == "CREATE":
        require(seen == set(RESOURCES), "CREATE resource list does not match the reviewed template.")

def main(work):
    require(aws("sts", "get-caller-identity")["Account"] == ACCOUNT, "Wrong AWS account.")
    commit = os.environ["AI4NG_SOURCE_SHA"]
    require(re.fullmatch(r"[0-9a-f]{40}", commit) and commit == os.environ["CODEBUILD_RESOLVED_SOURCE_VERSION"],
            "Source revision mismatch.")
    require(os.environ["ARTIFACT_BUCKET"] == BUCKET, "Unexpected artifact bucket.")
    kind = stack_type()
    # Compare normalized newlines to the reviewed Git template (Windows-compatible).
    source = Path("infra/template.yaml").read_text(encoding="utf-8")
    require(hashlib.sha256(source.encode()).hexdigest() == TEMPLATE_SHA256,
            "Application template changed; review and update the pinned fingerprint.")
    app = work / "app"
    require((app / "AI4NGClassifierLambda.dll").is_file(), "Published assembly missing.")
    runtime = json.loads((app / "AI4NGClassifierLambda.runtimeconfig.json").read_text())
    require(runtime["runtimeOptions"]["tfm"] == "net10.0", "Expected .NET 10 output.")
    archive = work / "classifier.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as out:
        for f in sorted(app.rglob("*")):
            if f.is_file():
                out.write(f, f.relative_to(app).as_posix())
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    key = f"{STACK}/ci/{commit}/{digest}.zip"
    version = aws("s3api", "put-object", "--bucket", BUCKET, "--key", key,
                  "--body", str(archive)).get("VersionId")
    require(version and version != "null", "Artifact bucket must be versioned.")
    old = "      CodeUri: ../src/AI4NGClassifierLambda"
    require(source.count(old) == 1, "Unexpected CodeUri.")
    new = ("      CodeUri:\n"
           f"        Bucket: {json.dumps(BUCKET)}\n"
           f"        Key: {json.dumps(key)}\n"
           f"        Version: {json.dumps(version)}")
    template = work / "packaged.yaml"
    template.write_text(source.replace(old, new), encoding="utf-8")
    name = f"bath-classifier-{commit[:12]}-{uuid.uuid4().hex[:8]}"
    plan = aws("cloudformation", "create-change-set", "--stack-name", STACK,
               "--change-set-name", name, "--change-set-type", kind,
               "--template-body", "file://" + str(template),
               "--parameters", "ParameterKey=Environment,ParameterValue=prod",
               "ParameterKey=DeploymentTarget,ParameterValue=bath",
               "--capabilities", "CAPABILITY_NAMED_IAM",
               "--description", f"Classifier commit {commit}; ZIP SHA256 {digest}")["Id"]
    print("Unexecuted preview:", plan, flush=True)
    for _ in range(120):
        result = aws("cloudformation", "describe-change-set", "--stack-name", STACK,
                     "--change-set-name", plan)
        status = result["Status"]
        if status == "CREATE_COMPLETE":
            require(result["ExecutionStatus"] == "AVAILABLE", "Preview not available.")
            require(not result.get("RoleARN"), "Unexpected deployment role.")
            validate_changes(result, kind)
            (work / "change.txt").write_text(plan, encoding="utf-8")
            return
        if status == "FAILED":
            reason = result.get("StatusReason", "")
            if kind == "UPDATE" and ("didn't contain changes" in reason or "No updates are to be performed" in reason):
                print("No changes:", reason)
                (work / "change.txt").write_text("NO_CHANGES", encoding="utf-8")
                return
            raise RuntimeError(reason)
        time.sleep(5)
    raise RuntimeError("Preview timed out; inspect the ARN above. Nothing was executed.")

if __name__ == "__main__":
    try:
        main(Path(sys.argv[1]))
    except Exception as exc:
        sys.exit("STOP: " + str(exc))
