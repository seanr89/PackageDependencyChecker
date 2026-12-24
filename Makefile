SHELL := /bin/bash
.DEFAULT_GOAL := help

SOLUTION := PackageDependencyChecker.slnx
BACKEND_PROJECT := backend/DepAnalyzer.Api/DepAnalyzer.Api.csproj
FRONTEND_DIR := frontend

DIST_DIR := dist
PACKAGE_DIR := $(DIST_DIR)/app
PACKAGE_ARCHIVE := $(DIST_DIR)/package-dependency-checker.tar.gz

RUN_DIR := .run
BACKEND_PID := $(RUN_DIR)/backend.pid
FRONTEND_PID := $(RUN_DIR)/frontend.pid
PACKAGED_PID := $(RUN_DIR)/packaged.pid
BACKEND_LOG := $(RUN_DIR)/backend.log
FRONTEND_LOG := $(RUN_DIR)/frontend.log
PACKAGED_LOG := $(RUN_DIR)/packaged.log

BACKEND_HOST := 127.0.0.1
BACKEND_PORT := 5080
FRONTEND_PORT := 5173
BACKEND_URL := http://$(BACKEND_HOST):$(BACKEND_PORT)
FRONTEND_URL := http://localhost:$(FRONTEND_PORT)

.PHONY: help install build build-backend build-frontend test package \
        run start run-packaged stop restart status logs clean

help: ## Show available make targets
	@echo "PackageDependencyChecker — Local Dev & Packaging Targets"
	@echo ""
	@awk 'BEGIN {FS = ":.*## "} /^[a-zA-Z0-9_-]+:.*## / {printf "  \033[36m%-16s\033[0m %s\n", $$1, $$2}' $(MAKEFILE_LIST)

install: ## Install frontend dependencies and restore .NET packages
	dotnet restore $(SOLUTION)
	cd $(FRONTEND_DIR) && npm ci

build: build-backend build-frontend ## Build both backend and frontend

build-backend: ## Build the .NET solution
	dotnet build $(SOLUTION)

build-frontend: ## Build the frontend production bundle
	@if [ ! -d "$(FRONTEND_DIR)/node_modules" ]; then \
		cd $(FRONTEND_DIR) && npm ci; \
	fi
	cd $(FRONTEND_DIR) && npm run build

test: ## Run backend and frontend unit/integration tests
	dotnet test $(SOLUTION)
	cd $(FRONTEND_DIR) && npm test -- --run

package: build-frontend ## Publish self-contained backend + SPA bundle to dist/
	@rm -rf $(PACKAGE_DIR) $(PACKAGE_ARCHIVE)
	@mkdir -p $(PACKAGE_DIR)
	dotnet publish $(BACKEND_PROJECT) -c Release -o $(PACKAGE_DIR)
	@rm -rf $(PACKAGE_DIR)/wwwroot
	@cp -R $(FRONTEND_DIR)/dist $(PACKAGE_DIR)/wwwroot
	tar -czf $(PACKAGE_ARCHIVE) -C $(DIST_DIR) app
	@echo ""
	@echo "Packaged app directory: $(PACKAGE_DIR)"
	@echo "Packaged archive:       $(PACKAGE_ARCHIVE)"

start: run ## Alias for 'run'

run: ## Build and start backend API and frontend dev server together locally
	@mkdir -p $(RUN_DIR)
	@if [ -f "$(PACKAGED_PID)" ] && kill -0 $$(cat $(PACKAGED_PID)) 2>/dev/null; then \
		echo "Packaged service is currently running. Stopping it first..."; \
		$(MAKE) stop; \
	fi
	@if [ -f "$(BACKEND_PID)" ] && kill -0 $$(cat $(BACKEND_PID)) 2>/dev/null; then \
		echo "Backend is already running (PID $$(cat $(BACKEND_PID)))."; \
	else \
		echo "Building backend..."; \
		dotnet build $(BACKEND_PROJECT) --nologo -v minimal; \
		echo "Starting backend API on $(BACKEND_URL)..."; \
		nohup dotnet run --no-build --project $(BACKEND_PROJECT) --urls "$(BACKEND_URL)" > $(BACKEND_LOG) 2>&1 </dev/null & \
		echo $$! > $(BACKEND_PID); \
	fi
	@if [ ! -d "$(FRONTEND_DIR)/node_modules" ]; then \
		echo "Installing frontend dependencies..."; \
		cd $(FRONTEND_DIR) && npm ci; \
	fi
	@if [ -f "$(FRONTEND_PID)" ] && kill -0 $$(cat $(FRONTEND_PID)) 2>/dev/null; then \
		echo "Frontend is already running (PID $$(cat $(FRONTEND_PID)))."; \
	else \
		echo "Starting frontend dev server on $(FRONTEND_URL)..."; \
		nohup npm --prefix $(FRONTEND_DIR) run dev -- --port $(FRONTEND_PORT) > $(FRONTEND_LOG) 2>&1 </dev/null & \
		echo $$! > $(FRONTEND_PID); \
	fi
	@echo "Waiting for services to become ready..."
	@ready=0; \
	for i in $$(seq 1 30); do \
		if curl -sf "$(BACKEND_URL)/api/health" >/dev/null 2>&1 && curl -sf "$(FRONTEND_URL)" >/dev/null 2>&1; then \
			ready=1; \
			break; \
		fi; \
		sleep 0.5; \
	done; \
	if [ $$ready -eq 1 ]; then \
		echo ""; \
		echo "Services are running:"; \
		echo "  Frontend: $(FRONTEND_URL)"; \
		echo "  Backend:  $(BACKEND_URL) (health: $(BACKEND_URL)/api/health)"; \
		echo "  Logs:     $(RUN_DIR)/backend.log, $(RUN_DIR)/frontend.log"; \
		echo "Run 'make stop' to stop all services."; \
	else \
		echo "Warning: Timed out waiting for services. Check logs with 'make logs'." >&2; \
		exit 1; \
	fi

run-packaged: ## Start the packaged single-process app (builds package if missing)
	@mkdir -p $(RUN_DIR)
	@if [ ! -f "$(PACKAGE_DIR)/DepAnalyzer.Api.dll" ]; then \
		$(MAKE) package; \
	fi
	@if ([ -f "$(BACKEND_PID)" ] && kill -0 $$(cat $(BACKEND_PID)) 2>/dev/null) || \
	    ([ -f "$(FRONTEND_PID)" ] && kill -0 $$(cat $(FRONTEND_PID)) 2>/dev/null); then \
		echo "Dev services are currently running. Stopping them first..."; \
		$(MAKE) stop; \
	fi
	@if [ -f "$(PACKAGED_PID)" ] && kill -0 $$(cat $(PACKAGED_PID)) 2>/dev/null; then \
		echo "Packaged app is already running (PID $$(cat $(PACKAGED_PID)))."; \
	else \
		echo "Starting packaged app on $(BACKEND_URL)..."; \
		(cd $(PACKAGE_DIR) && { nohup dotnet DepAnalyzer.Api.dll --urls "$(BACKEND_URL)" > "$(CURDIR)/$(PACKAGED_LOG)" 2>&1 </dev/null & echo $$! > "$(CURDIR)/$(PACKAGED_PID)"; }); \
	fi
	@echo "Waiting for packaged app to become ready..."
	@ready=0; \
	for i in $$(seq 1 30); do \
		if curl -sf "$(BACKEND_URL)/api/health" >/dev/null 2>&1; then \
			ready=1; \
			break; \
		fi; \
		sleep 0.5; \
	done; \
	if [ $$ready -eq 1 ]; then \
		echo ""; \
		echo "Packaged app is running:"; \
		echo "  App & API: $(BACKEND_URL)"; \
		echo "  Logs:      $(PACKAGED_LOG)"; \
		echo "Run 'make stop' to stop it."; \
	else \
		echo "Warning: Timed out waiting for packaged app. Check $(PACKAGED_LOG)." >&2; \
		exit 1; \
	fi

stop: ## Stop all locally running services
	@stop_tree() { \
		local pid=$$1; \
		local sig=$${2:-TERM}; \
		local children; \
		children=$$(pgrep -P "$$pid" 2>/dev/null || true); \
		for child in $$children; do \
			stop_tree "$$child" "$$sig"; \
		done; \
		kill -$$sig "$$pid" 2>/dev/null || true; \
	}; \
	stop_service() { \
		local name=$$1; \
		local pidfile=$$2; \
		if [ ! -f "$$pidfile" ]; then \
			return 0; \
		fi; \
		local pid=$$(cat "$$pidfile"); \
		if [ -n "$$pid" ] && kill -0 "$$pid" 2>/dev/null; then \
			echo "Stopping $$name (PID $$pid)..."; \
			stop_tree "$$pid" TERM; \
			for i in $$(seq 1 20); do \
				if ! kill -0 "$$pid" 2>/dev/null; then \
					break; \
				fi; \
				sleep 0.25; \
			done; \
			if kill -0 "$$pid" 2>/dev/null; then \
				stop_tree "$$pid" KILL; \
			fi; \
			echo "Stopped $$name."; \
		else \
			echo "$$name is not running (removing stale PID file)."; \
		fi; \
		rm -f "$$pidfile"; \
	}; \
	stop_service "backend" "$(BACKEND_PID)"; \
	stop_service "frontend" "$(FRONTEND_PID)"; \
	stop_service "packaged app" "$(PACKAGED_PID)"

restart: stop run ## Restart all local dev services

status: ## Show status of local services
	@check_service() { \
		local name=$$1; \
		local pidfile=$$2; \
		local url=$$3; \
		if [ -f "$$pidfile" ] && kill -0 $$(cat "$$pidfile") 2>/dev/null; then \
			echo "$$name: running (PID $$(cat "$$pidfile")) — $$url"; \
		else \
			echo "$$name: stopped"; \
		fi; \
	}; \
	check_service "Backend " "$(BACKEND_PID)" "$(BACKEND_URL)"; \
	check_service "Frontend" "$(FRONTEND_PID)" "$(FRONTEND_URL)"; \
	check_service "Packaged" "$(PACKAGED_PID)" "$(BACKEND_URL)"

logs: ## Show recent logs from running services
	@for f in $(BACKEND_LOG) $(FRONTEND_LOG) $(PACKAGED_LOG); do \
		if [ -f "$$f" ]; then \
			echo "=== $$f ==="; \
			tail -n 40 "$$f"; \
			echo ""; \
		fi; \
	done
	@if [ ! -f "$(BACKEND_LOG)" ] && [ ! -f "$(FRONTEND_LOG)" ] && [ ! -f "$(PACKAGED_LOG)" ]; then \
		echo "No log files found in $(RUN_DIR)/."; \
	fi

clean: stop ## Stop services and remove build, package, and runtime artifacts
	dotnet clean $(SOLUTION) --nologo -v minimal
	rm -rf $(DIST_DIR) $(RUN_DIR) $(FRONTEND_DIR)/dist
