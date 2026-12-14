// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

// ErrorBoundary Component for WebUI
// Validates: Requirements 1.5

import { Component, ErrorInfo, ReactNode } from 'react';
import {
  Box,
  Button,
  Card,
  CardContent,
  Typography,
  Alert,
  AlertTitle,
} from '@mui/material';
import { Refresh as RefreshIcon, BugReport as BugReportIcon } from '@mui/icons-material';
import i18n from 'i18next';
import { isChunkLoadError } from './chunkError';

interface ErrorBoundaryProps {
  children: ReactNode;
  fallback?: ReactNode;
  onReset?: () => void;
  /**
   * Смена значения сбрасывает ошибку (обычно — путь страницы). Без этого упавшая страница оставляла
   * заглушку ошибки и на всех следующих: граница вокруг Outlet не перемонтируется при переходе.
   * Сброс по ключу, а не `key` на границе: `key` перемонтировал бы и исправную страницу (например,
   * главную при переключении вкладок `/t/:tabId`).
   */
  resetKey?: unknown;
}

interface ErrorBoundaryState {
  hasError: boolean;
  error: Error | null;
  errorInfo: ErrorInfo | null;
}

/**
 * ErrorBoundary component that catches React errors and displays a fallback UI
 */
class ErrorBoundary extends Component<ErrorBoundaryProps, ErrorBoundaryState> {
  constructor(props: ErrorBoundaryProps) {
    super(props);
    this.state = {
      hasError: false,
      error: null,
      errorInfo: null,
    };
  }

  static getDerivedStateFromError(error: Error): Partial<ErrorBoundaryState> {
    return {
      hasError: true,
      error,
    };
  }

  componentDidUpdate(prevProps: ErrorBoundaryProps): void {
    if (this.state.hasError && !Object.is(prevProps.resetKey, this.props.resetKey)) {
      this.setState({ hasError: false, error: null, errorInfo: null });
    }
  }

  componentDidCatch(error: Error, errorInfo: ErrorInfo): void {
    // Log error to console in development
    if (import.meta.env.DEV) {
      console.error('ErrorBoundary caught an error:', error, errorInfo);
    }

    this.setState({
      error,
      errorInfo,
    });

    // TODO: Send error to logging service in production
  }

  handleReset = (): void => {
    this.setState({
      hasError: false,
      error: null,
      errorInfo: null,
    });

    // Call custom reset handler if provided
    if (this.props.onReset) {
      this.props.onReset();
    }
  };

  handleReload = (): void => {
    window.location.reload();
  };

  render(): ReactNode {
    if (this.state.hasError) {
      // Use custom fallback if provided
      if (this.props.fallback) {
        return this.props.fallback;
      }

      const chunkError = isChunkLoadError(this.state.error);

      // Default error UI
      return (
        <Box
          display="flex"
          alignItems="center"
          justifyContent="center"
          minHeight="100vh"
          bgcolor="background.default"
          p={3}
        >
          <Card sx={{ maxWidth: 600, width: '100%' }}>
            <CardContent>
              <Box display="flex" alignItems="center" gap={2} mb={2}>
                <BugReportIcon color="error" sx={{ fontSize: 40 }} />
                <Typography variant="h5" component="h1">
                  {i18n.t('error.title')}
                </Typography>
              </Box>

              {chunkError ? (
                <Alert severity="info" sx={{ mb: 3 }}>
                  <AlertTitle>{i18n.t('common:error.chunkTitle')}</AlertTitle>
                  {i18n.t('common:error.chunkBody')}
                </Alert>
              ) : (
                <>
                  <Alert severity="error" sx={{ mb: 3 }}>
                    <AlertTitle>{i18n.t('error.appError')}</AlertTitle>
                    {this.state.error?.message || i18n.t('error.unexpected')}
                  </Alert>

                  <Typography variant="body2" color="text.secondary" paragraph>
                    {i18n.t('error.body')}
                  </Typography>
                </>
              )}

              {import.meta.env.DEV && this.state.errorInfo && (
                <Box
                  sx={{
                    mt: 2,
                    p: 2,
                    bgcolor: 'grey.100',
                    borderRadius: 1,
                    maxHeight: 200,
                    overflow: 'auto',
                  }}
                >
                  <Typography variant="caption" component="pre" sx={{ whiteSpace: 'pre-wrap' }}>
                    {this.state.errorInfo.componentStack}
                  </Typography>
                </Box>
              )}

              <Box display="flex" gap={2} mt={3}>
                {!chunkError && (
                  <Button
                    variant="contained"
                    color="primary"
                    startIcon={<RefreshIcon />}
                    onClick={this.handleReset}
                    fullWidth
                  >
                    {i18n.t('error.tryAgain')}
                  </Button>
                )}
                <Button
                  variant={chunkError ? 'contained' : 'outlined'}
                  color="primary"
                  onClick={this.handleReload}
                  fullWidth
                >
                  {i18n.t('error.reload')}
                </Button>
              </Box>
            </CardContent>
          </Card>
        </Box>
      );
    }

    return this.props.children;
  }
}

export default ErrorBoundary;
