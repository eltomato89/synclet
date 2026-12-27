import { Module } from '@nestjs/common';
import { JwtModule } from '@nestjs/jwt';
import { AppLoginController } from './app-login.controller';
import { AppLoginService } from './app-login.service';
import { AuthController } from './auth.controller';
import { AuthGuard } from './auth.guard';
import { AuthService } from './auth.service';
import { DevicesService } from './devices.service';
import { RateLimits } from './rate-limit';
import { ServerConfigService } from './server-config.service';
import { SetupController } from './setup.controller';
import { SetupToken } from './setup-token';
import { UsernameCaseCheck } from './username-case-check';
import { UsersService } from './users.service';
import { SsoSettingsService } from '../sso/sso-settings.service';

@Module({
  imports: [JwtModule.register({})],
  controllers: [SetupController, AuthController, AppLoginController],
  providers: [SetupToken, UsernameCaseCheck, AppLoginService, RateLimits, AuthGuard, AuthService, DevicesService, ServerConfigService, UsersService, SsoSettingsService],
  exports: [RateLimits, AuthGuard, AuthService, DevicesService, ServerConfigService, UsersService, SsoSettingsService],
})
export class AuthModule {}
