import type { StatusTone } from "@/components/copilot/panel-header";
import type { HostProviderState } from "@/lib/host/protocol";

export function providerTone(state: HostProviderState): StatusTone {
  switch (state) {
    case "ready":
      return "success";
    case "checking":
      return "muted";
    case "signed-out":
      return "warning";
    case "not-installed":
      return "danger";
  }
}
