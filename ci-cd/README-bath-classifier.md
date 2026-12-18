# Bath Classifier API CI

The personal-dev build is separate. This pipeline uses the published main branch, Bath account 748752133403 in eu-west-2, and starts manually. It uses the working Upload CI GitHub connection; ensure the GitHub App grants access to this repository.

Run from the Classifier API checkout after pulling main.

```powershell
python ci-cd/bath_classifier.py
dotnet test test/AI4NGClassifierLambda.Tests/AI4NGClassifierLambda.Tests.csproj -c Release -p:PublishReadyToRun=false
python ci-cd/bath_classifier.py --preview-pipeline
```

Review the exact CI change set printed by CloudFormation before creating the CI stack. Expect BuildLogs, BuildRole, BuildProject, PipelineRole and ClassifierPipeline. No application resources are created by this CI stack. BuildRole can create and inspect application change sets but cannot execute them or pass a CloudFormation service role. The pipeline starts its first execution when created. Later builds are started manually.

The build checks the source revision, tests .NET 10, packages the Lambda in the versioned SAM artifact bucket, pins the ZIP hash and version, and previews the application stack AI4NG-ClassifierApi-prod with Environment=prod and DeploymentTarget=bath. The initial CREATE change set must add only the 17 reviewed application resources (one Lambda, one role, one log group, one integration, twelve routes and one invocation permission). On future UPDATEs the preview accepts only an in-place Lambda code change; infrastructure changes require reviewing the template fingerprint and change validation.

Review the exact CLASSIFIER_CHANGE_SET ARN reported by the successful CodeBuild execution. Use the Bath profile to describe the change set, including its Description (Git revision and package digest), parameters, and every resource change. Execute it manually only after approval. Do not execute a failed build's change set or an obsolete preview. For a pending initial CREATE review, do not make another preview until the current one has been reviewed; if abandoned, review the empty REVIEW_IN_PROGRESS stack before removing it. No build automatically changes production.

After the application is created, verify both MI and mVEP routes use the existing participant JWT authorizer, reject unauthenticated access, and retrieve only the authenticated user's own classifier. Use synthetic or approved test records. Do not share tokens or EEG data in logs.
