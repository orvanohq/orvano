import { EntryFrame } from "@/auth/entry-frame";

/** Setup and sign in: no rail, no drawer, the mark and the theme menu, one centered card (spec 0010). */
export default function EntryLayout({ children }: LayoutProps<"/">) {
  return <EntryFrame>{children}</EntryFrame>;
}
