import { useState } from "react";
import { Outlet } from "react-router-dom";
import { Menu } from "lucide-react";
import { Button } from "@/components/ui/button";
import {
  Sheet,
  SheetContent,
  SheetTitle,
  SheetDescription,
  SheetTrigger,
} from "@/components/ui/sheet";
import { AuthenticatedArea } from "../auth/AuthenticatedArea";
import { SidebarNavigation } from "./SidebarNavigation";
import { ResourceSearch } from "./ResourceSearch";
export function AppShell() {
  const [open, setOpen] = useState(false);
  return (
    <AuthenticatedArea>
      <div className="min-h-screen bg-background">
        <aside className="fixed inset-y-0 left-0 hidden w-64 border-r border-sidebar-border bg-sidebar text-sidebar-foreground md:block">
          <SidebarNavigation onNavigate={() => {}} />
        </aside>
        <div className="min-w-0 md:pl-64">
          <header className="sticky top-0 z-30 flex h-14 min-w-0 items-center gap-3 border-b border-border bg-background px-4">
            <Sheet open={open} onOpenChange={setOpen}>
              <SheetTrigger asChild>
                <Button
                  variant="ghost"
                  size="icon"
                  aria-label="Open navigation"
                  className="shrink-0 md:hidden"
                >
                  <Menu className="h-5 w-5" />
                </Button>
              </SheetTrigger>
              <SheetContent side="left" className="w-72 bg-sidebar p-0 text-sidebar-foreground">
                <SheetTitle className="sr-only">Navigation</SheetTitle>
                <SheetDescription className="sr-only">
                  Workspace navigation and account
                </SheetDescription>
                <SidebarNavigation onNavigate={() => setOpen(false)} />
              </SheetContent>
            </Sheet>
            <span className="hidden text-sm font-medium sm:inline">Selfrun</span>
            <ResourceSearch />
          </header>
          <main className="mx-auto min-w-0 max-w-7xl p-4 md:p-6">
            <Outlet />
          </main>
        </div>
      </div>
    </AuthenticatedArea>
  );
}
