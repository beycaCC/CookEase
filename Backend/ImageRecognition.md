# Image recognition

Upload a real photo to `POST /api/imageRecognition` as `multipart/form-data` with a file field named `image`. The controller calls the external model and returns food JSON without saving anything to inventory.

| File | Purpose |
| --- | --- |
| `src/CookEase.Api/Controllers/ImageRecognitionController.cs` | Authenticated upload endpoint for one JPEG/PNG per request. |
| `src/CookEase.Application/ImageRecognition/IImageRecognitionClient.cs` | Application interface accepting image bytes and a media type, returning `JsonElement`. |
| `src/CookEase.Infrastructure/ImageRecognition/ImageRecognitionClient.cs` | Sends the image, requests structured output, validates the response, and removes the provider's response envelope. |
| `src/CookEase.Infrastructure/ImageRecognition/ImageRecognitionOptions.cs` | Provider, model ID, and API key settings. |
| `tests/CookEase.Infrastructure.Tests/ImageRecognitionClientTests.cs` | Offline tests for request formatting, validation, failures, cancellation, and registration. |
| `tests/CookEase.Infrastructure.Tests/ImageRecognitionEndpointTests.cs` | Upload validation tests plus a live test that sends each photo in a folder through the actual endpoint and saves its response. |
| `tests/CookEase.Infrastructure.Tests/ImageRecognitionComparisonTests.cs` | Opt-in live comparison using the same images and prompt for each configured model. |

The client uses the Chat Completions HTTP format supported by [OpenAI vision](https://developers.openai.com/api/docs/guides/images-vision) and [Gemini's compatibility API](https://ai.google.dev/gemini-api/docs/openai). [Structured outputs](https://developers.openai.com/api/docs/guides/structured-outputs) request a common JSON schema. There are no new SDK dependencies. Provider-native features are outside this initial comparison.

## Configure the client

In Visual Studio, right-click **CookEase.Api → Manage User Secrets**. Merge these settings into the existing JSON, preserving your database connection string:

```json
{
  "ImageRecognition": {
    "Provider": "Gemini",
    "Model": "REPLACE_WITH_IMAGE_AND_STRUCTURED_OUTPUT_CAPABLE_MODEL_ID",
    "ApiKey": "YOUR_GEMINI_API_KEY"
  }
}
```

Use `OpenAI` with an OpenAI model ID and OpenAI API key to switch providers. Obtain keys from [Google AI Studio](https://aistudio.google.com/apikey) or the [OpenAI API platform](https://platform.openai.com/api-keys). Choose a currently available model supporting both images and structured outputs from the [Gemini model catalog](https://ai.google.dev/gemini-api/docs/models) or [OpenAI model catalog](https://developers.openai.com/api/docs/models). Model selection is deliberately explicit so changing a default cannot silently change cost or behavior.

An unconfigured client does not prevent other API features from starting; it raises a configuration error when called. User Secrets are for local development. A container can receive `ImageRecognition__Provider`, `ImageRecognition__Model`, and `ImageRecognition__ApiKey` as environment variables; the current Compose file does not forward them automatically.

Once injected as `IImageRecognitionClient`, call:

```csharp
var image = await File.ReadAllBytesAsync("fridge.jpg", cancellationToken);
var result = await imageRecognitionClient.RecognizeAsync(image, "image/jpeg", cancellationToken);
var json = result.GetRawText();
```

Input is JPEG or PNG, at most 10 MiB. Convert iPhone HEIC photos before calling. The client checks size and file signatures; the provider decodes the actual image. Requests time out after 90 seconds through the registered HTTP client and are not automatically retried. HTTP errors retain their status code without including provider response bodies in exceptions. Invalid, refused, or incomplete responses are rejected.

Example food output:

```json
{
  "items": [
    {
      "itemName": "Milk",
      "amount": null,
      "unit": null,
      "expirationDate": null,
      "notes": "Quantity and printed date are not readable."
    }
  ],
  "warnings": []
}
```

Units are `Piece`, `Gram`, `Kilogram`, `Milliliter`, or `Liter`. Unknown amount and unit are both `null`. A date must be a readable, unambiguous printed expiration/use-by/best-before date, not an estimated shelf life or receipt date. The prompt asks the model to explain label ambiguity in notes. Validation checks the format, not whether a model's claim is true: users must review suggestions before saving. Barcode decoding and product-database lookup are separate future work.

## Try your own photos through the endpoint

After configuring `ImageRecognition` in User Secrets above:

**Visual Studio (no terminal required):**

1. Choose **Test → Configure Run Settings → Select Solution Wide runsettings File** and select `ImageRecognition.runsettings` in the solution root.
2. Open **Test → Test Explorer**. Build the solution if the tests are not listed.
3. Search for `Real_photos_are_uploaded` and right-click `Real_photos_are_uploaded_to_the_endpoint_and_responses_are_saved_for_review` → **Run**. Choose **Debug** instead to stop at breakpoints in `ImageRecognitionController` or `ImageRecognitionClient`.
4. Select the finished test and view its output for statuses and response file paths. JSON files are under `Backend/tests/refridgerator test images/results/<run>/`.

The selected settings enable real provider calls and filter the run to this photo test. Deselect the file under **Test → Configure Run Settings** when returning to ordinary offline tests. The key stays in User Secrets; the run-settings file contains no credentials. Relative image-folder paths are resolved from the test assembly's output directory, so the same settings work in Debug and Release.

**PowerShell alternative:**

1. The current photos are `1.jpg` and `2.jpg` in `Backend/tests/refridgerator test images`. Add more `.jpg`, `.jpeg`, or `.png` photos there to include them in the run. No manifest or expected labels are needed for this test. For private photos, you can instead use the Git-ignored `image-recognition-local` folder and change the path below.
2. Run the commands below from the repository root. The test starts CookEase's actual ASP.NET API pipeline in a test host, uploads each photo to `POST /api/imageRecognition`, and calls your configured real AI provider.
3. Open `Backend/tests/refridgerator test images/results/<run>/`. Each photo has a corresponding response, such as `1.jpg.json`. Results are ignored by Git. Compare the food names, quantities, and dates with what you can see in that photo. A 200 response confirms a valid result, not recognition accuracy.

```powershell
$env:COOKEASE_RUN_LIVE_VISION_TESTS = '1'
$env:COOKEASE_VISION_IMAGES = (Resolve-Path './Backend/tests/refridgerator test images').Path
try {
    dotnet test CookEase.sln --configuration Release --filter 'Category=LiveImageRecognitionEndpoint' --logger 'console;verbosity=detailed'
} finally {
    Remove-Item Env:COOKEASE_RUN_LIVE_VISION_TESTS
    Remove-Item Env:COOKEASE_VISION_IMAGES
}
```

This makes one paid/provider request per valid photo. No separately running API or PostgreSQL is required for this test. It uses the existing **test-only** authentication handler because registration/login endpoints aren't implemented yet. It does not bypass authentication on the normally running API. The real provider, prompt, controller, multipart binding, validation, and JSON response are exercised; authentication and database services are supplied by the test host. The test fails if any photo returns a non-200 status and saves those error responses too.

### Upload manually to a running API

Once a valid login token is available, use Postman: **POST** `http://localhost:8080/api/imageRecognition`, **Authorization → Bearer Token**, then **Body → form-data**, key `image`, type **File**, and select a photo. Send each image separately.

Or run this from the repository root in PowerShell, with `$accessToken` set to a real token:

```powershell
curl.exe http://localhost:8080/api/imageRecognition -H "Authorization: Bearer $accessToken" -F "image=@Backend/tests/refridgerator test images/1.jpg;type=image/jpeg"
```

`CookEase.Api.http` also contains fridge/food upload examples for VS Code REST Client. Visual Studio 2022's built-in `.http` editor [does not support binary file bodies and multipart file inclusion](https://learn.microsoft.com/en-us/aspnet/core/test/http-files?view=aspnetcore-10.0#unsupported-syntax); use the folder-based test or Postman/curl instead.

| Status | Meaning |
| --- | --- |
| 200 | Food JSON returned; inspect accuracy against the photo. |
| 400 | Missing/empty image, malformed upload, or bytes don't match the media type. |
| 401 | A real login token is required on the running API. |
| 413 | Image exceeds 10 MiB (the server also limits the whole upload request). |
| 415 | Image media type isn't JPEG or PNG. |
| 502 | External provider request failed, was refused, or produced invalid/incomplete JSON. |
| 503 | Provider/model/key configuration is missing or invalid. |
| 504 | Provider timed out. |

## Compare models using labelled images (optional)

1. Create an `image-recognition-local` folder in the repository root (Git ignores it). Put JPEG/PNG samples there: a fridge, receipts, readable package labels, blurry labels, and images without food. Use the same images for all candidates.
2. Copy the [example manifest](tests/CookEase.Infrastructure.Tests/ImageRecognitionCases.example.json) into that folder as `cases.json`. Replace its filenames and expected English food names with your own verified labels. Paths are relative to the manifest. An empty expected array is valid for an image without food. Do not use model-generated labels as ground truth.
3. Add a separate candidate list to **CookEase.Api's User Secrets**, alongside the existing settings:

```json
{
  "ImageRecognitionComparison": {
    "Candidates": [
      {
        "Provider": "Gemini",
        "Model": "YOUR_GEMINI_MODEL_ID",
        "ApiKey": "YOUR_GEMINI_API_KEY"
      },
      {
        "Provider": "OpenAI",
        "Model": "YOUR_OPENAI_MODEL_ID",
        "ApiKey": "YOUR_OPENAI_API_KEY"
      }
    ]
  }
}
```

You can compare several models from the same provider, or start with one candidate. The test reads the API project's User Secrets directly, then environment variable overrides; no running API or database is needed.

Run from the repository root in PowerShell:

```powershell
$env:COOKEASE_RUN_LIVE_VISION_TESTS = '1'
$env:COOKEASE_VISION_CASES = (Resolve-Path ./image-recognition-local/cases.json).Path
try {
    dotnet test CookEase.sln --configuration Release --filter 'Category=LiveImageRecognition' --logger 'console;verbosity=detailed'
} finally {
    Remove-Item Env:COOKEASE_RUN_LIVE_VISION_TESTS
    Remove-Item Env:COOKEASE_VISION_CASES
}
```

Enabling this sends your sample images to each configured provider and may incur charges: one call per candidate per image, sequentially, without retries. Keep keys in User Secrets, not the manifest. Results contain recognized image text; they are saved under the test build's ignored `TestResults` directory, with the path printed in test output.

The report records each provider/model, image, elapsed milliseconds, food-name precision/recall/F1, full food JSON, or failure category/status. A provider failure is recorded and the other comparisons continue; the test fails at the end if any calls failed. A passing test means calls completed with valid output, not that recognition is accurate.

Names are compared as case-insensitive, trimmed sets. Precision penalizes extra foods; recall penalizes missing foods; F1 combines both. Synonyms such as `egg` and `eggs` count as different, and repeated items are counted once. Review these mismatches manually. Amounts, units, dates, and label interpretation require manual comparison against your images. The report does not measure billing cost; check provider usage/billing separately. Repeat a representative set to understand latency and accuracy variation before choosing a model. No provider has been ranked yet.

Ordinary `dotnet test CookEase.sln --configuration Release` runs offline checks and reports the live comparison as skipped unless explicitly enabled.
