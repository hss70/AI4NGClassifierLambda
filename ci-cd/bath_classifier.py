"""Bath preflight and optional unexecuted CI-stack preview; never deploy the application."""
import argparse
import json
from pathlib import Path
import subprocess
import sys

ACCOUNT = "748752133403"
REGION = "eu-west-2"
CI = "AI4NG-ClassifierCI-prod"
REPO = "hss70/AI4NGClassifierLambda"
BUCKET = f"ai4ng-prod-sam-artifacts-{ACCOUNT}"
AWS = ["--profile", "bath", "--region", REGION, "--no-cli-pager"]

def require(ok, msg):
    if not ok:
        raise RuntimeError(msg)

def aws(*args):
    p = subprocess.run(["aws", *args, *AWS, "--output", "json"], capture_output=True, text=True)
    require(p.returncode == 0, p.stderr.strip())
    return json.loads(p.stdout or "{}")

def git(*args):
    p = subprocess.run(["git", *args], capture_output=True, text=True)
    require(p.returncode == 0, p.stderr.strip())
    return p.stdout.strip()

def main(preview):
    require(Path("ci-cd/classifier-bath.yaml").is_file(), "Run from the Classifier API root.")
    require(aws("sts", "get-caller-identity")["Account"] == ACCOUNT, "Wrong AWS account.")
    exports = {e["Name"]: e["Value"] for e in aws("cloudformation", "list-exports")["Exports"]}
    suffixes = ("SharedHttpApiId", "ParticipantAuthorizerId", "EEGClassifierTableName",
                "EEGClassifierTableArn", "ProcessingStatusTableName", "ProcessingStatusTableArn",
                "FBCSPSessionFilesTableName", "FBCSPSessionFilesTableArn", "EEGResultsBucketName",
                "EEGResultsBucketArn", "SamArtifactBucketName", "SamArtifactBucketArn")
    required = ["AI4NG-prod-" + x for x in suffixes] + ["NetworkStack-PrivateSG", "NetworkStack-PrivateSubnetIds"]
    require(all(exports.get(k) for k in required), "Missing exports: " + ", ".join(k for k in required if not exports.get(k)))
    require(exports["AI4NG-prod-SamArtifactBucketName"] == BUCKET
            and exports["AI4NG-prod-SamArtifactBucketArn"] == "arn:aws:s3:::" + BUCKET,
            "Unexpected SAM artifact bucket.")
    table = aws("dynamodb", "describe-table", "--table-name", "ai4ng-prod-mvep-classifier-parameters")["Table"]
    require(table["TableStatus"] == "ACTIVE", "MVEP classifier table is not active.")
    indexes = {i["IndexName"]: i["IndexStatus"] for i in table.get("GlobalSecondaryIndexes", [])}
    require(all(indexes.get(i) == "ACTIVE" for i in ["SessionIdTimestampIndex", "UserIdTimestampIndex"]),
            "MVEP indexes not active.")
    config = aws("codepipeline", "get-pipeline", "--name", "AI4NG-UploadCI-prod")["pipeline"]
    source = config["stages"][0]["actions"][0]["configuration"]
    conn = source["ConnectionArn"]
    require(conn.startswith(f"arn:aws:codeconnections:{REGION}:{ACCOUNT}:connection/"),
            "Unexpected Upload pipeline connection.")
    connection = aws("codeconnections", "get-connection", "--connection-arn", conn)["Connection"]
    require(connection["ConnectionStatus"] == "AVAILABLE" and connection["ProviderType"] == "GitHub",
            "Connection not available.")
    print("Bath exports, MVEP indexes and Upload CI connection verified.")
    print("Connection:", connection["ConnectionName"])
    if not preview:
        print("Read-only preflight complete.")
        return
    require(git("branch", "--show-current") == "main", "Use main for the reviewed deployment.")
    require(not git("status", "--porcelain", "--untracked-files=no"), "Tracked changes must be reviewed first.")
    head = git("rev-parse", "HEAD")
    remote = git("ls-remote", f"https://github.com/{REPO}.git", "refs/heads/main").split()
    require(remote and head == remote[0], "Local HEAD must match published main.")
    print("Previewing CI stack for", head, flush=True)
    command = ["aws", "cloudformation", "deploy", "--template-file", "ci-cd/classifier-bath.yaml",
               "--stack-name", CI, "--parameter-overrides", "ConnectionArn=" + conn, "DetectChanges=false",
               "--capabilities", "CAPABILITY_NAMED_IAM", "--no-execute-changeset", *AWS]
    require(subprocess.run(command).returncode == 0, "CI preview failed.")
    print("Inspect the unexecuted CI change set. No application release was made.")

if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("--preview-pipeline", action="store_true")
    args = cli.parse_args()
    try:
        main(args.preview_pipeline)
    except Exception as exc:
        sys.exit("STOP: " + str(exc))
