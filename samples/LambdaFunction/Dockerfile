FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/ src/
COPY samples/LambdaFunction/ samples/LambdaFunction/
RUN dotnet publish samples/LambdaFunction -c Release -r linux-arm64 --self-contained false -o /out

FROM public.ecr.aws/lambda/dotnet:8
COPY --from=build /out/ ${LAMBDA_TASK_ROOT}
CMD ["LambdaFunction::LambdaFunction.Function::Handler"]
