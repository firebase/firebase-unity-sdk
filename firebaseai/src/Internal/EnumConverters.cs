/*
 * Copyright 2025 Google LLC
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *      http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

namespace Firebase.AI.Internal
{
  // Contains extension methods for converting shared enums to strings.
  internal static class EnumConverters
  {
    public static string ResponseModalityToString(this ResponseModality modality)
    {
      return modality switch
      {
        ResponseModality.Text => "TEXT",
        ResponseModality.Image => "IMAGE",
        ResponseModality.Audio => "AUDIO",
        _ => throw new System.ArgumentOutOfRangeException(nameof(modality), "Unsupported Modality type")
      };
    }

    public static string LiveFunctionBehaviorToString(this LiveFunctionBehavior behavior)
    {
      return behavior switch
      {
        LiveFunctionBehavior.Blocking => "BLOCKING",
        LiveFunctionBehavior.NonBlocking => "NON_BLOCKING",
        _ => throw new System.ArgumentOutOfRangeException(nameof(behavior), "Unsupported LiveFunctionBehavior type")
      };
    }

    public static string FunctionResponseSchedulingToString(this FunctionResponseScheduling scheduling)
    {
      return scheduling switch
      {
        FunctionResponseScheduling.Silent => "SILENT",
        FunctionResponseScheduling.WhenIdle => "WHEN_IDLE",
        FunctionResponseScheduling.Interrupt => "INTERRUPT",
        _ => throw new System.ArgumentOutOfRangeException(nameof(scheduling), "Unsupported FunctionResponseScheduling type")
      };
    }
  }

}
